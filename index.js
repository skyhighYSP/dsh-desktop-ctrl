/**
 * dsh-desktop-ctrl — 不抢鼠标、不抢焦点的桌面操控工具。
 *
 * 设计约束（用户明确要求）：
 *   1. 不常驻。每次调用起一个 DeskCtl.exe 执行一条指令，进程立即退出；
 *      插件卸载后磁盘上不留下任何后台进程，也不写开机启动项。
 *   2. 不抢鼠标、不抢焦点。分三层：
 *      ① 按钮优先 BM_CLICK —— 直接给按钮发通知，纯消息，实测零副作用；
 *      ② 再走 UIA（InvokePattern / ValuePattern / SelectionItemPattern），由目标程序
 *         自己完成动作；个别程序的 UIA 响应会顺手 SetFocus，所以每次调用前后
 *         比对前台窗口，只在“新前台属于目标进程”时还回去；
 *      ③ 都没命中才 PostMessage 后台消息投递。
 *      三层都不移动物理光标。
 *   3. 中文安全。写文本先试纯消息 WM_CHAR（最不打扰），再回读校验是否真落地，
 *      没落地才用 ValuePattern.SetValue 覆盖写入。
 *
 * 所有原生调用都在 bin/DeskCtl.exe 里（C# 编译，源码 bin/DeskCtl.cs 同目录）。
 * 这里只负责：解析目标窗口、拼参数、起进程、回收输出。
 */
import { spawn } from 'node:child_process'
import { copyFileSync, mkdirSync, statSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { tmpdir } from 'node:os'
import { fileURLToPath } from 'node:url'

export const name = 'desktop-ctrl'
export const inject = ['tools']

const HERE = dirname(fileURLToPath(import.meta.url))
const SRC_EXE = join(HERE, 'bin', 'DeskCtl.exe')

/**
 * 为什么要把 exe 复制出来再跑：
 * 如果插件装在带 Low 强制标签的目录下（比如 C:\dsh），从那里启动的进程继承
 * LOW 完整性，UIPI 会挡掉它发往普通程序的所有输入（WM_CHAR 返回 err=5，
 * 点击也无效）。复制到 %LOCALAPPDATA% 下，新文件继承中完整性，输入才通得过。
 */
const RUN_DIR = join(process.env.LOCALAPPDATA ?? tmpdir(), 'dsh-desktop-ctrl')
const EXE = join(RUN_DIR, 'DeskCtl.exe')

let exeReady = false

// 当前动作所在的桌面。空串=用户当前桌面；否则是独立桌面名（如 AgentDesk）。
// 在独立桌面启动程序后，后续 tree/invoke/type/shot 都自动切到那张桌子，
// 这样窗口不在用户桌面上也能照常操作，而用户的鼠标和前台始终不受影响。
let activeDesk = ''

/** 给原生调用加 --desk 前缀；vlaunch/vwins 自己接受桌面名，不加前缀。 */
function deskArgs(argv) {
  if (!activeDesk) return argv
  const head = argv[0]
  if (head === 'vlaunch' || head === 'vwins') return argv
  return [head, '--desk', activeDesk, ...argv.slice(1)]
}

function ensureExe() {
  if (exeReady) return EXE
  try {
    mkdirSync(RUN_DIR, { recursive: true })
    const src = statSync(SRC_EXE)
    let stale = true
    try {
      const dst = statSync(EXE)
      stale = dst.size !== src.size || dst.mtimeMs < src.mtimeMs
    } catch { }
    if (stale) copyFileSync(SRC_EXE, EXE)
    exeReady = true
    return EXE
  } catch {
    // 复制失败就直接用原位置；至少查询类操作（列窗口、截图、UIA 调用）还能用。
    return SRC_EXE
  }
}

/** 单次原生调用的兜底超时：截图/枚举在慢机器上可能拖到几秒，但不该无限等。 */
const CALL_TIMEOUT_MS = 20000

/**
 * 起一次 DeskCtl.exe 并收集输出。
 * @param {string[]} argv - DeskCtl 子命令与参数。
 * @returns {Promise<{code:number, out:string}>}
 */
function deskctl(argv) {
  return new Promise((resolve) => {
    let child
    try {
      child = spawn(ensureExe(), deskArgs(argv), { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] })
    } catch (error) {
      resolve({ code: -1, out: `无法启动 DeskCtl.exe：${String(error?.message ?? error)}` })
      return
    }
    const chunks = []
    const errs = []
    let settled = false
    const finish = (code, extra) => {
      if (settled) return
      settled = true
      clearTimeout(timer)
      const text = Buffer.concat(chunks).toString('utf8').trim()
      const err = Buffer.concat(errs).toString('utf8').trim()
      resolve({ code, out: extra ? `${text}\n${extra}`.trim() : (text || err) })
    }
    const timer = setTimeout(() => {
      try { child.kill() } catch { }
      finish(-2, `（超时 ${CALL_TIMEOUT_MS}ms，已终止）`)
    }, CALL_TIMEOUT_MS)
    child.stdout.on('data', (b) => chunks.push(b))
    child.stderr.on('data', (b) => errs.push(b))
    child.on('error', (e) => finish(-1, `无法启动 DeskCtl.exe：${String(e?.message ?? e)}`))
    child.on('close', (code) => finish(typeof code === 'number' ? code : -1))
  })
}

/** 一行窗口记录：hwnd \t WxH \t @x,y \t class \t title */
function parseWindows(text) {
  const out = []
  for (const line of text.split(/\r?\n/)) {
    if (!line.trim()) continue
    const parts = line.split('\t')
    if (parts.length < 5) continue
    out.push({ handle: parts[0], size: parts[1], origin: parts[2], cls: parts[3], title: parts.slice(4).join('\t') })
  }
  return out
}

/**
 * 把用户给的窗口标识（句柄或标题片段）解析成句柄。
 * 标题匹配不区分大小写，优先精确相等，其次取第一个包含匹配。
 * @param {string} wanted
 * @returns {Promise<{handle:string, title:string}|null>}
 */
async function resolveWindow(wanted) {
  const raw = String(wanted ?? '').trim()
  if (!raw) return null
  // 独立桌面里 EnumWindows 枚举不到窗口，必须用 vwins 走 EnumDesktopWindows。
  const listed = activeDesk ? await deskctl(['vwins', activeDesk]) : await deskctl(['wins'])
  const windows = parseWindows(listed.out)

  if (/^\d+$/.test(raw)) {
    const hit = windows.find((w) => w.handle === raw)
    return { handle: raw, title: hit ? hit.title : '' }
  }

  const needle = raw.toLowerCase()
  const exact = windows.find((w) => w.title.toLowerCase() === needle)
  if (exact) return { handle: exact.handle, title: exact.title }
  const partial = windows.find((w) => w.title.toLowerCase().includes(needle))
  if (partial) return { handle: partial.handle, title: partial.title }
  return null
}

/** 让每个动作都能用标题而不是句柄来指定窗口，错误信息里给出可选项。 */
async function needWindow(value) {
  const win = await resolveWindow(value)
  if (win === null) {
    const listed = activeDesk ? await deskctl(['vwins', activeDesk]) : await deskctl(['wins'])
    const names = parseWindows(listed.out).map((w) => `- ${w.title || '(无标题)'}`).join('\n')
    return { error: `没找到窗口「${value}」。当前${activeDesk ? '独立桌面' : '可见'}窗口：\n${names || '(无)'}` }
  }
  return { win }
}

const ACTIONS = ['windows', 'tree', 'invoke', 'click', 'type', 'key', 'shot', 'vlaunch', 'vwins', 'closeapp']

async function runAction(args) {
  const action = String(args.action ?? '')
  // 桌面作用域：给了 desk 就读那张桌面的窗口，且后续动作都挂到那张桌子。
  activeDesk = String(args.desk ?? '').trim()

  if (action === 'windows') {
    const listed = activeDesk ? await deskctl(['vwins', activeDesk]) : await deskctl(['wins'])
    if (listed.code !== 0) return { ok: false, text: listed.out }
    const windows = parseWindows(listed.out)
    const text = windows.map((w) => `${w.handle}  ${w.size}  ${w.origin}  ${w.title || '(无标题)'}`).join('\n')
    return { ok: true, text: text || '当前没有可见的顶层窗口。', windows }
  }

  // 在独立桌面启动程序：窗口和用户桌面前台完全隔离，不会跳到用户眼前。
  if (action === 'vlaunch') {
    if (!args.file) return { ok: false, text: 'vlaunch 需要 file（要启动的程序路径，如 C:\\Windows\\System32\\notepad.exe）。' }
    const desk = activeDesk || 'AgentDesk'
    activeDesk = desk
    const r = await deskctl(['vlaunch', String(args.file), desk])
    // 从输出里解析出窗口句柄，回传给调用方，方便紧接着用其它动作操作。
    const m = /VWINDOW\s+(\d+)/.exec(r.out)
    const win = m ? { handle: m[1], title: '' } : undefined
    return { ok: r.code === 0, text: r.out, ...(win ? { window: win } : {}) }
  }

  // 列出独立桌面上的窗口。
  if (action === 'vwins') {
    const listed = await deskctl(['vwins', activeDesk || 'AgentDesk'])
    if (listed.code !== 0) return { ok: false, text: listed.out }
    const windows = parseWindows(listed.out)
    const text = windows.map((w) => `${w.handle}  ${w.size}  ${w.origin}  ${w.title || '(无标题)'}`).join('\n')
    return { ok: true, text: text || '独立桌面上没有可见窗口。', windows }
  }

  // 关掉独立桌面里某个窗口所属的进程，用来清理遗留程序。
  if (action === 'closeapp') {
    const found = await needWindow(args.window)
    if (found.error) return { ok: false, text: found.error }
    const r = await deskctl(['closeapp', found.win.handle])
    return { ok: r.code === 0, text: r.out, window: found.win }
  }

  if (action === 'tree') {
    const found = await needWindow(args.window)
    if (found.error) return { ok: false, text: found.error }
    const depth = Number.isInteger(args.depth) && args.depth > 0 ? args.depth : 4
    const r = await deskctl(['tree', found.win.handle, String(depth)])
    return { ok: r.code === 0, text: r.out, window: found.win }
  }

  if (action === 'invoke') {
    const found = await needWindow(args.window)
    if (found.error) return { ok: false, text: found.error }
    if (!args.name) return { ok: false, text: 'invoke 需要 name（控件名称）。先用 action=tree 查看有哪些控件。' }
    const r = await deskctl(['invoke', found.win.handle, String(args.name)])
    return { ok: r.code === 0, text: r.out, window: found.win }
  }

  if (action === 'click') {
    const found = await needWindow(args.window)
    if (found.error) return { ok: false, text: found.error }
    if (!Number.isInteger(args.x) || !Number.isInteger(args.y)) {
      return { ok: false, text: 'click 需要整数坐标 x / y（相对窗口客户区左上角）。' }
    }
    const r = await deskctl(['click', found.win.handle, String(args.x), String(args.y)])
    return { ok: r.code === 0, text: r.out, window: found.win }
  }

  if (action === 'type') {
    const found = await needWindow(args.window)
    if (found.error) return { ok: false, text: found.error }
    if (typeof args.text !== 'string' || args.text.length === 0) {
      return { ok: false, text: 'type 需要 text。' }
    }
    const r = await deskctl(['type', found.win.handle, args.text])
    return { ok: r.code === 0, text: r.out, window: found.win }
  }

  if (action === 'key') {
    const found = await needWindow(args.window)
    if (found.error) return { ok: false, text: found.error }
    const vk = String(args.vk ?? '').trim()
    if (!/^[0-9a-fA-F]{1,4}$/.test(vk)) return { ok: false, text: 'key 需要十六进制虚拟键码 vk，例如 0D 表示回车。' }
    const r = await deskctl(['key', found.win.handle, vk])
    return { ok: r.code === 0, text: r.out, window: found.win }
  }

  // shot
  const found = await needWindow(args.window)
  if (found.error) return { ok: false, text: found.error }
  if (!args.path) return { ok: false, text: 'shot 需要 path（PNG 输出路径）。' }
  const r = await deskctl(['shot', found.win.handle, String(args.path)])
  return { ok: r.code === 0, text: r.out, window: found.win }
}

const definition = {
  name: 'desktop_control',
  description:
    '不移动鼠标、不抢焦点地操作 Windows 窗口：按控件名点击、按坐标点击、写文本、发送按键、查看控件树、截图。'
    + '动作优先走纯消息（BM_CLICK / PostMessage）和 UIA 接口，由目标程序自己完成；UIA 若顺手把目标窗口顶到前台，会在动作后立刻还回去。'
    + '全程不移动物理光标。每次调用启动一个一次性进程，执行完立即退出，不常驻后台。'
    + '推荐顺序：先用 action=windows 找到窗口，再用 action=tree 看到控件名，然后用 action=invoke 按名字操作（比坐标稳定）；'
    + '只有自绘、UIA 不暴露控件的界面才用 click 坐标或 type。'
    + '截图得到的是目标窗口自身的画面，即使它被别的窗口挡住也能拍到。'
    + '要开程序又不想让它跳到用户眼前，用 action=vlaunch 在独立桌面启动（窗口挂在另一张桌子上，用户桌面和前台纹丝不动），'
    + '之后带 desk 参数即可继续操作那张桌面的窗口；用完用 closeapp 关掉。',
  parameters: {
    action: {
      type: 'string',
      enum: ACTIONS,
      required: true,
      description:
        'windows=列出可见顶层窗口；tree=列出某窗口的控件与可用的自动化模式；'
        + 'invoke=按控件名触发该控件；click=在客户区坐标处点击；type=向窗口写入文本；'
        + 'key=发送一个按键；shot=把窗口画面存成 PNG；'
        + 'vlaunch=在独立桌面启动程序（不跳到用户眼前）；vwins=列出独立桌面的窗口；closeapp=按窗口关掉所属进程。',
    },
    window: {
      type: 'string',
      description:
        '目标窗口：句柄数字，或标题里的一段文字（不区分大小写，优先精确匹配）。'
        + '除 windows 外的动作都需要它。tools 里出现的窗口标题可能含空格，原样传入即可。',
    },
    name: {
      type: 'string',
      description: 'invoke 用：控件名称，必须与 action=tree 输出里的 name 完全一致（含中文与标点）。',
    },
    x: { type: 'integer', description: 'click 用：相对窗口客户区左上角的横向像素。' },
    y: { type: 'integer', description: 'click 用：相对窗口客户区左上角的纵向像素。' },
    text: { type: 'string', description: 'type 用：要写入的文本。中文、emoji 均可。' },
    vk: { type: 'string', description: 'key 用：十六进制虚拟键码，如 0D 回车、1B 退出、09 Tab。' },
    path: { type: 'string', description: 'shot 用：PNG 输出路径。用绝对路径，或相对当前工作目录。' },
    depth: { type: 'integer', description: 'tree 用：控件树展开深度，默认 4。' },
    desk: { type: 'string', description: '独立桌面名（如 AgentDesk）。给了就在那张桌面列窗口/操作，vlaunch 默认用 AgentDesk。不填=操作用户当前桌面。' },
    file: { type: 'string', description: 'vlaunch 用：要启动的程序路径，如 C:\\Windows\\System32\\notepad.exe。' },
  },
  output: {
    schema: {
      type: 'object',
      properties: {
        ok: { type: 'boolean' },
        text: { type: 'string' },
        window: {
          type: 'object',
          properties: {
            handle: { type: 'string' },
            title: { type: 'string' },
          },
        },
      },
      required: ['ok', 'text'],
    },
    render(_args, value) {
      return [{ type: 'text', text: value.text }]
    },
  },
  execute(args) {
    return runAction(args)
  },
}

export function apply(ctx) {
  // 让插件在缺依赖时明确失败一次，而不是每个 tool 调用都报同样的错。
  try {
    statSync(SRC_EXE)
    ensureExe()
  } catch {
    ctx.logger?.warn?.(`[desktop-ctrl] 找不到 ${SRC_EXE}，桌面操控工具不会工作。`)
  }

  const dispose = ctx.tools.register(definition)
  return () => {
    if (typeof dispose === 'function') dispose()
  }
}
