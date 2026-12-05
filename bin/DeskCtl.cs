using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

// DeskCtl —— 一次性命令行工具：执行一条桌面指令后立即退出，不常驻、不驻留托盘。
// 原则：UIA 接口优先（不动鼠标、不抢焦点）；UIA 未命中才回退后台消息。
class DeskCtl
{
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr lp);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr h, EnumProc cb, IntPtr lp);
    // —— 独立桌面（豆包那种“另一张桌子”）：CreateDesktop 建桌面，lpDesktop 把进程挂上去。
    // 跨桌面操作窗口前必须 SetThreadDesktop，否则 GetWindowRect 等一律返回 0。
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateDesktopW(string d, string dev, IntPtr dm, uint f, uint acc, IntPtr sa);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr OpenDesktopW(string d, uint f, bool inherit, uint acc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetThreadDesktop(IntPtr h);
    [DllImport("user32.dll")] static extern bool EnumDesktopWindows(IntPtr h, EnumProc cb, IntPtr lp);
    const uint DESKTOP_READOBJECTS = 0x0001, DESKTOP_WRITEOBJECTS = 0x0002, DESKTOP_ENUMERATE = 0x0004;
    const uint DESKTOP_GENERIC_ALL = 0x10000000;
    static IntPtr VDesk(string name)
    {
        IntPtr h = OpenDesktopW(name, 0, false, DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS | DESKTOP_ENUMERATE);
        Console.WriteLine("VDESK_OPEN " + name + "=" + h);
        if (h == IntPtr.Zero) return IntPtr.Zero;
        if (!SetThreadDesktop(h)) { Console.WriteLine("VDESK_SETFAIL err=" + Marshal.GetLastWin32Error()); return IntPtr.Zero; }
        Console.WriteLine("VDESK_SET OK");
        return h;
    }
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLengthW(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder s, int m);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder s, int m);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref Point p);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageW(IntPtr h, uint m, IntPtr w, string l);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr h);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr h, int w, int hh);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr h, IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr h);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr d, int x, int y, int w, int hh, IntPtr s, int sx, int sy, uint rop);

    [StructLayout(LayoutKind.Sequential)]
    struct GUITHREADINFO
    {
        public int cbSize; public int flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public RECT rcCaret;
    }
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint tid, ref GUITHREADINFO gti);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);

    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr p, int access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr token, int cls, IntPtr buf, int len, out int ret);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern int GetProcessId(IntPtr h);
    [DllImport("advapi32.dll")] static extern IntPtr GetSidSubAuthority(IntPtr sid, int index);
    [DllImport("advapi32.dll")] static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

    // —— 前台守卫：个别 UIA 响应（例如 WinForms 的 Invoke）会顺手 SetFocus，
    // 偶发把目标窗口顶到前台。这里在动作前记一次、动作后检查，只有“新前台
    // 属于目标进程”才还回去，绝不碰用户正在用的别的窗口。
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);

    // —— 不抢前台地启动一个程序 ——
    // 踩过的两条死路：CreateProcess（加 SW_SHOWNOACTIVATE 也一样）起的记事本窗口
    // 根本不进用户的可见桌面；powershell Start-Process 能起在用户桌面，但会把窗口
    // 顶到前台。只有 ShellExecuteEx + SEE_MASK_NOACTIVATE 两全。
    // 还有个前提：调用方必须是 MEDIUM。LOW 进程无权抑制前台切换，照样抢。
    const uint SEE_MASK_NOCLOSEPROCESS = 0x00000040;
    const uint SEE_MASK_FLAG_NO_UI = 0x00000400;
    const uint SEE_MASK_NOACTIVATE = 0x00000080;
    const int SW_SHOWNOACTIVATE = 4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHELLEXECUTEINFO
    {
        public int cbSize; public uint fMask; public IntPtr hwnd;
        public string lpVerb; public string lpFile; public string lpParameters;
        public string lpDirectory; public int nShow; public IntPtr hInstApp;
        public IntPtr lpIDList; public string lpClass; public IntPtr hkeyClass;
        public uint dwHotKey; public IntPtr hIconOrMonitor; public IntPtr hProcess;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ShellExecuteExW(ref SHELLEXECUTEINFO sei);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb; public string lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string app, string cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool f);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    const uint GA_ROOT = 2;

    const uint WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;
    const uint WM_CHAR = 0x0102, WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101;
    const uint BM_CLICK = 0x00F5;

    static IntPtr H(string s) { return new IntPtr(long.Parse(s)); }

    static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        try { SetProcessDPIAware(); } catch { }
        if (args.Length == 0) { Console.WriteLine("usage: deskctl <cmd> ..."); return 2; }
        try
        {
            // --desk <name>：把本线程挂到独立桌面，之后所有窗口操作都落在那张桌子上。
            // 这就是“豆包虚拟桌面”的关键——用户自己的桌面和前台纹丝不动。
            string[] a = args;
            if (args.Length >= 3 && args[1] == "--desk")
            {
                IntPtr hd = VDesk(args[2]);
                if (hd == IntPtr.Zero) { Console.WriteLine("VDESK_FAIL"); return 6; }
                a = new string[args.Length - 2];
                a[0] = args[0];
                for (int k = 3; k < args.Length; k++) a[k - 2] = args[k];
            }
            switch (a[0])
            {
                case "wins": return Wins(a);
                case "il": return Il();
                case "tree": return Tree(a);
                case "invoke": return InvokeByName(a);
                case "setvalue": return SetValue(a);
                case "click": return ClickAt(a);
                case "type": return TypeAt(a);
                case "key": return KeyAt(a);
                case "shot": return Shot(a);
                case "frame": return Frame(a);
                case "launch": return Launch(a);
                case "vlaunch": return VLaunch(a);
                case "vwins": return VWins(a);
                case "closeapp": return CloseApp(a);
            }
            Console.WriteLine("unknown cmd: " + a[0]); return 2;
        }
        catch (Exception ex) { Console.WriteLine("ERR " + ex.GetType().Name + ": " + ex.Message); return 1; }
    }

    // ---------- 查询 ----------

    /// 报告本进程的完整性级别。UIPI 会挡掉低完整性进程发往普通程序的输入，
    /// 所以排障时先看这一行：LOW 说明 exe 放在了带强制标签的目录里。
    static int Il()
    {
        string who = "?";
        try { who = System.Security.Principal.WindowsIdentity.GetCurrent().Name; } catch { }
        IntPtr token;
        if (!OpenProcessToken(GetCurrentProcess(), 0x0008, out token))
        {
            Console.WriteLine("open-token-failed " + Marshal.GetLastWin32Error());
            return 1;
        }
        int size = 1024;
        IntPtr buf = Marshal.AllocHGlobal(size);
        int ret;
        try
        {
            if (!GetTokenInformation(token, 25, buf, size, out ret))
            {
                Console.WriteLine("query-failed " + Marshal.GetLastWin32Error());
                return 1;
            }
            IntPtr sid = Marshal.ReadIntPtr(buf, 0);
            int count = Marshal.ReadByte(GetSidSubAuthorityCount(sid), 0);
            IntPtr p = GetSidSubAuthority(sid, count - 1);
            long rid = (uint)Marshal.ReadInt32(p);
            string n;
            switch (rid)
            {
                case 0x0000: n = "UNTRUSTED"; break;
                case 0x1000: n = "LOW"; break;
                case 0x2000: n = "MEDIUM"; break;
                case 0x3000: n = "HIGH"; break;
                case 0x4000: n = "SYSTEM"; break;
                default: n = "OTHER"; break;
            }
            Console.WriteLine(who + " IL=" + n + " (0x" + rid.ToString("X") + ")");
        }
        finally { Marshal.FreeHGlobal(buf); }
        return 0;
    }

    static int Wins(string[] a)
    {
        var sb = new StringBuilder();
        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            if (!IsWindowVisible(h)) return true;
            int len = GetWindowTextLengthW(h);
            if (len == 0) return true;
            RECT r; GetWindowRect(h, out r);
            int w = r.Right - r.Left, hh = r.Bottom - r.Top;
            if (w <= 0 || hh <= 0 || r.Left <= -20000) return true;
            var t = new StringBuilder(len + 2); GetWindowTextW(h, t, t.Capacity);
            var cn = new StringBuilder(256); GetClassNameW(h, cn, 256);
            sb.AppendLine(h.ToInt64() + "\t" + w + "x" + hh + "\t@" + r.Left + "," + r.Top + "\t" + cn + "\t" + t);
            return true;
        }, IntPtr.Zero);
        Console.Write(sb.ToString());
        return 0;
    }

    static int Tree(string[] a)
    {
        var root = AutomationElement.FromHandle(H(a[1]));
        if (root == null) { Console.WriteLine("no automation root"); return 1; }
        int maxDepth = a.Length > 2 ? int.Parse(a[2]) : 6;
        int n = 0;
        Dump(root, 0, maxDepth, ref n);
        Console.WriteLine("nodes=" + n);
        return 0;
    }

    static void Dump(AutomationElement e, int depth, int maxDepth, ref int n)
    {
        if (depth > maxDepth || n > 200) return;
        n++;
        string pats = "";
        foreach (var pr in new[] { ValuePattern.Pattern, InvokePattern.Pattern, TogglePattern.Pattern,
            SelectionItemPattern.Pattern, TextPattern.Pattern, ExpandCollapsePattern.Pattern, ScrollPattern.Pattern })
        {
            // 部分节点（UWP 桥接、正在销毁的窗口）查模式会抛异常，单独兜住。
            try
            {
                object o; if (e.TryGetCurrentPattern(pr, out o)) pats += pr.ProgrammaticName.Replace("PatternIdentifiers.Pattern", "") + ",";
            }
            catch { }
        }
        AutomationElement.AutomationElementInformation c;
        try { c = e.Current; } catch { return; }
        var r = c.BoundingRectangle;
        string name = (c.Name ?? "").Replace("\t", " ").Replace("\n", " ");
        string text = "";
        try
        {
            object tp;
            if (e.TryGetCurrentPattern(TextPattern.Pattern, out tp))
            {
                var t = ((TextPattern)tp).DocumentRange.GetText(400);
                if (t != null) text = t.Replace("\t", " ").Replace("\r", " ").Replace("\n", " ");
            }
        }
        catch { }
        Console.WriteLine(new string(' ', depth * 2) + "[" + c.ControlType.ProgrammaticName.Replace("ControlType.", "") + "] name='" + name +
            "' id='" + c.AutomationId + "' cls=" + c.ClassName + " rect=" + (int)r.X + "," + (int)r.Y + "," + (int)r.Width + "x" + (int)r.Height +
            " pats=" + pats + (text.Length > 0 ? " TEXT='" + (text.Length > 120 ? text.Substring(0, 120) : text) + "'" : ""));
        // ControlViewWalker 跳过纯布局节点，输出更接近用户看到的界面。
        // 遍历途中元素可能失效（窗口正在销毁、UWP 桥接节点），逐个兜住，别让整棵树报错。
        AutomationElement ch;
        try { ch = TreeWalker.ControlViewWalker.GetFirstChild(e); } catch { return; }
        while (ch != null)
        {
            Dump(ch, depth + 1, maxDepth, ref n);
            try { ch = TreeWalker.ControlViewWalker.GetNextSibling(ch); } catch { return; }
        }
    }

    // ---------- 操作 ----------
    static AutomationElement FindByName(IntPtr hwnd, string name)
    {
        var root = AutomationElement.FromHandle(hwnd);
        if (root == null) return null;
        var cond = new PropertyCondition(AutomationElement.NameProperty, name);
        return root.FindFirst(TreeScope.Descendants, cond);
    }

    // —— 前台守卫实现 ——
    static IntPtr fgBefore;
    static void GuardBegin() { fgBefore = GetForegroundWindow(); }

    static void GuardEnd(IntPtr target)
    {
        IntPtr now = GetForegroundWindow();
        if (now == fgBefore || fgBefore == IntPtr.Zero || now == IntPtr.Zero) return;
        uint nowPid, tgtPid;
        GetWindowThreadProcessId(now, out nowPid);
        GetWindowThreadProcessId(target, out tgtPid);
        if (nowPid != tgtPid) return;   // 不是目标进程抢的，别多管闲事

        // 只做最轻的一次尝试。绝不 AttachThreadInput —— 实测那样会把
        // 整个桌面搞成“没有前台窗口”(GetForegroundWindow()==0)。
        if (SetForegroundWindow(fgBefore))
            Console.WriteLine("FG_RESTORED True");
    }

    // 读取窗口当前文本（用于校验消息是否真的落地）。取不到就返回 null。
    static string ReadText(IntPtr hwnd)
    {
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root == null) return null;
            var all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
            for (int i = 0; i < all.Count; i++)
            {
                object p;
                if (all[i].TryGetCurrentPattern(ValuePattern.Pattern, out p))
                    return ((ValuePattern)p).Current.Value;
            }
            for (int i = 0; i < all.Count; i++)
            {
                object p;
                if (all[i].TryGetCurrentPattern(TextPattern.Pattern, out p))
                    return ((TextPattern)p).DocumentRange.GetText(-1);
            }
        }
        catch { }
        return null;
    }

    static int InvokeByName(string[] a)
    {
        var el = FindByName(H(a[1]), a[2]);
        if (el == null) { Console.WriteLine("NOT_FOUND"); return 3; }
        object p;
        GuardBegin();
        try
        {
            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out p)) { ((InvokePattern)p).Invoke(); Console.WriteLine("INVOKED"); return 0; }
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out p)) { ((TogglePattern)p).Toggle(); Console.WriteLine("TOGGLED"); return 0; }
            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out p)) { ((SelectionItemPattern)p).Select(); Console.WriteLine("SELECTED"); return 0; }
        }
        finally { GuardEnd(H(a[1])); }
        Console.WriteLine("NO_INVOKE_PATTERN");
        return 4;
    }

    static int SetValue(string[] a)
    {
        var hwnd = H(a[1]);
        string val = a.Length > 2 ? a[2] : "";
        string target = a.Length > 3 ? a[3] : null;   // 可选：控件名
        var root = AutomationElement.FromHandle(hwnd);
        if (root == null) { Console.WriteLine("no automation root"); return 1; }
        AutomationElement tgt = null; object pat = null;
        if (target != null)
        {
            var el = FindByName(hwnd, target);
            if (el != null && el.TryGetCurrentPattern(ValuePattern.Pattern, out pat)) tgt = el;
        }
        if (tgt == null)
        {
            var all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
            for (int i = 0; i < all.Count; i++)
                if (all[i].TryGetCurrentPattern(ValuePattern.Pattern, out pat)) { tgt = all[i]; break; }
        }
        if (tgt == null) { Console.WriteLine("NO_VALUE_PATTERN"); return 4; }
        GuardBegin();
        try { ((ValuePattern)pat).SetValue(val); }
        finally { GuardEnd(hwnd); }
        Console.WriteLine("SET_OK " + val.Length + " chars");
        return 0;
    }

    // 坐标点击：先用 BM_CLICK 打中该点下的子按钮（最快、绝不动焦点），
    // 再退 UIA（带前台守卫），最后才回退原始鼠标消息。
    static int ClickAt(string[] a)
    {
        var hwnd = H(a[1]);
        int x = int.Parse(a[2]), y = int.Parse(a[3]);
        Point pt = new Point(x, y);
        ClientToScreen(hwnd, ref pt);

        // 1) BM_CLICK：找命中该屏幕点的子按钮窗口，直接发按钮通知
        IntPtr hit = IntPtr.Zero;
        EnumChildWindows(hwnd, (h, l) =>
        {
            var c = new StringBuilder(64); GetClassNameW(h, c, 64);
            string cn = c.ToString().ToUpperInvariant();
            if (!cn.Contains("BUTTON")) return true;
            RECT r; if (!GetWindowRect(h, out r)) return true;
            if (pt.X >= r.Left && pt.X <= r.Right && pt.Y >= r.Top && pt.Y <= r.Bottom) { hit = h; return false; }
            return true;
        }, IntPtr.Zero);
        if (hit != IntPtr.Zero)
        {
            SendMessage(hit, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
            Console.WriteLine("BM_CLICK 0x" + hit.ToString("X"));
            return 0;
        }

        // 2) UIA：找包含该屏幕点的可 Invoke 元素
        GuardBegin();
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root != null)
            {
                var all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                AutomationElement best = null; double bestArea = double.MaxValue;
                for (int i = 0; i < all.Count; i++)
                {
                    var e = all[i];
                    AutomationElement.AutomationElementInformation c;
                    try { c = e.Current; } catch { continue; }
                    var r = c.BoundingRectangle;
                    if (r.Width <= 0 || r.Height <= 0) continue;
                    if (pt.X < r.X || pt.Y < r.Y || pt.X > r.X + r.Width || pt.Y > r.Y + r.Height) continue;
                    object ip;
                    if (!e.TryGetCurrentPattern(InvokePattern.Pattern, out ip)
                        && !e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out ip)
                        && !e.TryGetCurrentPattern(TogglePattern.Pattern, out ip)) continue;
                    double area = r.Width * r.Height;
                    if (area < bestArea) { bestArea = area; best = e; }
                }
                if (best != null)
                {
                    object ip;
                    if (best.TryGetCurrentPattern(InvokePattern.Pattern, out ip)) { ((InvokePattern)ip).Invoke(); Console.WriteLine("UIA_INVOKE '" + best.Current.Name + "'"); return 0; }
                    if (best.TryGetCurrentPattern(TogglePattern.Pattern, out ip)) { ((TogglePattern)ip).Toggle(); Console.WriteLine("UIA_TOGGLE '" + best.Current.Name + "'"); return 0; }
                    if (best.TryGetCurrentPattern(SelectionItemPattern.Pattern, out ip)) { ((SelectionItemPattern)ip).Select(); Console.WriteLine("UIA_SELECT '" + best.Current.Name + "'"); return 0; }
                }
            }
        }
        catch (Exception ex) { Console.Write("[uia-fail:" + ex.GetType().Name + "] "); }
        finally { GuardEnd(hwnd); }

        // 2) 直接后台消息（不移动光标）
        IntPtr lp = (IntPtr)((y << 16) | (x & 0xFFFF));
        bool a1 = PostMessage(hwnd, WM_MOUSEMOVE, IntPtr.Zero, lp);
        bool a2 = PostMessage(hwnd, WM_LBUTTONDOWN, (IntPtr)1, lp);
        bool a3 = PostMessage(hwnd, WM_LBUTTONUP, IntPtr.Zero, lp);
        Console.WriteLine("POSTMSG move=" + a1 + " down=" + a2 + " up=" + a3);
        return a2 ? 0 : 5;
    }

    // 找到真正接收键盘输入的子窗口：优先用该 GUI 线程的焦点窗口，
    // 其次挑一个可见的、类名像编辑区的子窗口。直接往顶层窗口发 WM_CHAR
    // 只有少数老式程序认（记事本、浏览器都不是）。
    // 收集所有可能接收键盘输入的子窗口，按优先级排序：
    //   真正的编辑区（RichEditD2DPT）排最前，然后是其他 RichEdit / Edit，
    //   最后才是 NotepadTextBox 这类「容器壳」。UWP 记事本的壳会收下消息
    //   却不转给内部编辑区，所以不能让它挡在前面。
    static List<IntPtr> InputTargets(IntPtr hwnd)
    {
        var list = new List<IntPtr>();
        try
        {
            uint pid;
            uint tid = GetWindowThreadProcessId(hwnd, out pid);
            var gi = new GUITHREADINFO();
            gi.cbSize = Marshal.SizeOf(typeof(GUITHREADINFO));
            if (GetGUIThreadInfo(tid, ref gi) && gi.hwndFocus != IntPtr.Zero)
            {
                // 焦点窗口必须属于这棵窗口树，否则（比如用户焦点在别的程序）不能拿来用
                if (gi.hwndFocus == hwnd || GetAncestor(gi.hwndFocus, 1) == hwnd) list.Add(gi.hwndFocus);
            }
        }
        catch { }

        var edits = new List<IntPtr>();
        var shells = new List<IntPtr>();
        try
        {
            EnumChildWindows(hwnd, delegate(IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h)) return true;
                var cls = new StringBuilder(256);
                GetClassNameW(h, cls, 256);
                string c = cls.ToString();
                if (c == "RichEditD2DPT" || c.StartsWith("RichEdit") || c == "Edit"
                    || c == "TextBox" || c == "Chrome_RenderWidgetHostHWND")
                    edits.Add(h);
                else if (c == "NotepadTextBox")
                    shells.Add(h);
                return true;
            }, IntPtr.Zero);
        }
        catch { }

        foreach (var h in edits) if (!list.Contains(h)) list.Add(h);
        foreach (var h in shells) if (!list.Contains(h)) list.Add(h);
        if (list.Count == 0) list.Add(hwnd);
        return list;
    }

    static IntPtr InputTarget(IntPtr hwnd)
    {
        var l = InputTargets(hwnd);
        return l.Count > 0 ? l[0] : hwnd;
    }

    static int TypeAt(string[] a)
    {
        var hwnd = H(a[1]);
        string s = a.Length > 2 ? a[2] : "";

        // 1) 后台 WM_CHAR。这条路径纯消息，实测不移动光标、不改前台，
        //    最符合"不抢"的要求。但它只对 ASCII 安全——中文经 WM_CHAR 逐字符
        //    投递会被 RichEditD2DPT 串码成乱码（长度还会增加，光比长度会误判成功）。
        //    所以含非 ASCII 字符时直接跳过，交给下面的 ValuePattern。
        bool hasNonAscii = false;
        foreach (char ch in s) { if (ch > 0x7F) { hasNonAscii = true; break; } }
        var tried = new List<string>();
        if (!hasNonAscii)
        {
            foreach (var cand in InputTargets(hwnd))
            {
                string before = ReadText(hwnd);
                int ok = 0;
                foreach (char ch in s) { if (PostMessage(cand, WM_CHAR, (IntPtr)ch, IntPtr.Zero)) ok++; System.Threading.Thread.Sleep(6); }
                System.Threading.Thread.Sleep(120);
                string after = ReadText(hwnd);
                // 内容比对：必须真的读到刚写的那段才算落地，长度增加不算数。
                bool landed = ok == s.Length && after != null && after.Contains(s);
                tried.Add(cand + (ok == s.Length ? "(投递成功" : "(投递失败" + ok + "/" + s.Length) + (landed ? "且落地)" : "但未落地)"));
                if (landed)
                {
                    Console.WriteLine("WMCHAR " + ok + "/" + s.Length + " -> child " + cand);
                    return 0;
                }
            }
        }
        else tried.Add("跳过 WM_CHAR：含非 ASCII 字符，改走 UIA");

        // 2) ValuePattern：覆盖整段文本，中文安全；但 UIA 响应可能顺手
        //    SetFocus，所以要带前台守卫。
        GuardBegin();
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root != null)
            {
                var all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                for (int i = 0; i < all.Count; i++)
                {
                    object p;
                    if (!all[i].TryGetCurrentPattern(ValuePattern.Pattern, out p)) continue;
                    // 不靠 IsReadOnly 判断——UWP 记事本会报只读却依然接受 SetValue。
                    // 直接试写，抛异常就跳过换下一个。
                    try
                    {
                        ((ValuePattern)p).SetValue(s);
                        // 回读校验：SetValue 偶尔静默失败，必须读到一致内容才算成功。
                        System.Threading.Thread.Sleep(80);
                        string now = ReadText(hwnd);
                        if (now != null && now.Contains(s))
                        {
                            Console.WriteLine("VALUE_SET " + s.Length + " [-- 回读一致 --]");
                            return 0;
                        }
                        tried.Add("VALUE_SET 后回读不一致: " + (now == null ? "null" : now.Substring(0, Math.Min(now.Length, 40))));
                    }
                    catch { }
                }
            }
        }
        catch { }
        finally { GuardEnd(hwnd); }

        Console.WriteLine("FAILED " + string.Join("; ", tried));
        return 5;
    }

    static int KeyAt(string[] a)
    {
        var hwnd = H(a[1]);
        int vk = Convert.ToInt32(a[2], 16);
        bool d = PostMessage(hwnd, WM_KEYDOWN, (IntPtr)vk, IntPtr.Zero);
        System.Threading.Thread.Sleep(30);
        bool u = PostMessage(hwnd, WM_KEYUP, (IntPtr)vk, IntPtr.Zero);
        Console.WriteLine("KEY 0x" + vk.ToString("X2") + " down=" + d + " up=" + u);
        return d ? 0 : 5;
    }

    // ---------- 截图 ----------
    static int Shot(string[] a)
    {
        var hwnd = H(a[1]);
        string path = a[2];
        RECT r; GetWindowRect(hwnd, out r);
        int w = r.Right - r.Left, hh = r.Bottom - r.Top;
        if (w <= 0 || hh <= 0) { Console.WriteLine("bad rect"); return 1; }
        using (var bmp = new Bitmap(w, hh, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                IntPtr dc = g.GetHdc();
                bool okp = PrintWindow(hwnd, dc, 2);
                g.ReleaseHdc(dc);
                if (!okp) { Console.WriteLine("PRINTWINDOW_FAIL"); }
            }
            bmp.Save(path, ImageFormat.Png);
        }
        Console.WriteLine("SHOT " + path + " " + w + "x" + hh);
        return 0;
    }

    static int Frame(string[] a)
    {
        string path = a[1];
        int x = int.Parse(a[2]), y = int.Parse(a[3]), w = int.Parse(a[4]), hh = int.Parse(a[5]);
        IntPtr sdc = GetDC(IntPtr.Zero);
        IntPtr mdc = CreateCompatibleDC(sdc);
        IntPtr hb = CreateCompatibleBitmap(sdc, w, hh);
        IntPtr old = SelectObject(mdc, hb);
        BitBlt(mdc, 0, 0, w, hh, sdc, x, y, 0x00CC0020);
        using (var bmp = Image.FromHbitmap(hb)) bmp.Save(path, ImageFormat.Png);
        SelectObject(mdc, old); DeleteObject(hb); DeleteDC(mdc); ReleaseDC(IntPtr.Zero, sdc);
        Console.WriteLine("FRAME " + path + " " + w + "x" + hh);
        return 0;
    }

    // 启动一个程序，且**不把它顶到前台**。
    // 关键在 ShellExecuteEx 的 SEE_MASK_NOACTIVATE + SW_SHOWNOACTIVATE：
    // 单独 CreateProcess 起不来可见窗口（会话隔离），Start-Process 又会抢前台。
    // 另外这条只有从 MEDIUM 进程发起才有效——LOW 进程无权抑制前台切换。
    static int Launch(string[] a)
    {
        string file = a[1];
        string title = a.Length > 2 ? a[2] : null;
        IntPtr fgBefore = GetForegroundWindow();
        var sei = new SHELLEXECUTEINFO();
        sei.cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO));
        sei.lpVerb = "open";
        sei.lpFile = file;
        sei.nShow = SW_SHOWNOACTIVATE;
        sei.fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_FLAG_NO_UI | SEE_MASK_NOACTIVATE;
        if (!ShellExecuteExW(ref sei)) { Console.WriteLine("LAUNCH_FAIL err=" + Marshal.GetLastWin32Error()); return 5; }

        // 等窗口出现再返回句柄，方便紧接着操作。给了标题就按标题找，否则按进程找。
        uint pid = 0;
        if (sei.hProcess != IntPtr.Zero)
        {
            int p = GetProcessId(sei.hProcess);
            if (p > 0) pid = (uint)p;
        }
        IntPtr found = IntPtr.Zero;
        for (int i = 0; i < 50 && found == IntPtr.Zero; i++)
        {
            System.Threading.Thread.Sleep(100);
            // 第一轮按 pid 找；找不到就放宽为「任何可见的同程序窗口」——
            // 新版记事本是单实例多标签，ShellExecuteEx 会路由到已存在的进程。
            for (int pass = 0; pass < 2 && found == IntPtr.Zero; pass++)
            {
                bool loose = pass == 1;
                EnumWindows(delegate(IntPtr h, IntPtr l)
                {
                    if (!IsWindowVisible(h)) return true;
                    uint p; GetWindowThreadProcessId(h, out p);
                    if (!loose && pid != 0 && p != pid) return true;
                    var t = new StringBuilder(256); GetWindowTextW(h, t, 256);
                    if (t.Length == 0) return true;
                    if (title != null && t.ToString().IndexOf(title, StringComparison.OrdinalIgnoreCase) < 0) return true;
                    if (loose)
                    {
                        try
                        {
                            var pn = System.Diagnostics.Process.GetProcessById((int)p).ProcessName;
                            if (!string.Equals(pn, Path.GetFileNameWithoutExtension(file), StringComparison.OrdinalIgnoreCase)) return true;
                        }
                        catch { return true; }
                    }
                    found = h; return false;
                }, IntPtr.Zero);
                if (found != IntPtr.Zero) break;
            }
        }
        if (found == IntPtr.Zero) { Console.WriteLine("LAUNCHED 0 (窗口未出现)"); return 4; }

        // 守一次前台：新窗口自己可能稍后才把话题抢过去（记事本实测会晚 0.5~1s），
        // 所以盯一段时间，只要新前台属于这个程序，就还给用户原来那个窗口。
        uint wp; GetWindowThreadProcessId(found, out wp);
        bool restored = false;
        for (int i = 0; i < 16; i++)
        {
            IntPtr now = GetForegroundWindow();
            if (now != IntPtr.Zero)
            {
                uint np; GetWindowThreadProcessId(now, out np);
                if (np == wp || now == found)
                {
                    SetForegroundWindow(fgBefore);
                    restored = true;
                }
            }
            System.Threading.Thread.Sleep(100);
        }
        Console.WriteLine("LAUNCHED " + found + " winpid=" + wp + (restored ? " FG_RESTORED True" : ""));
        return 0;
    }

    // ---------- 独立桌面（豆包那种“另一张桌子”） ----------

    // 在独立桌面启动程序：窗口挂到那张桌子上，用户自己的桌面和前台纹丝不动。
    // 这是解决“开记事本跳到最上面”的根本办法——窗口根本不在用户那张桌子上。
    static int VLaunch(string[] a)
    {
        string file = a[1];
        string desk = a.Length > 2 ? a[2] : "AgentDesk";
        IntPtr hd = CreateDesktopW(desk, null, IntPtr.Zero, 0, DESKTOP_GENERIC_ALL, IntPtr.Zero);
        if (hd == IntPtr.Zero) hd = OpenDesktopW(desk, 0, false, DESKTOP_GENERIC_ALL);
        if (hd == IntPtr.Zero) { Console.WriteLine("VDESK_FAIL " + Marshal.GetLastWin32Error()); return 6; }
        Console.WriteLine("VDESK " + desk + " " + hd);
        if (!SetThreadDesktop(hd)) { Console.WriteLine("SETTHREADDESKTOP_FAIL " + Marshal.GetLastWin32Error()); return 6; }

        var si = new STARTUPINFO();
        si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
        si.lpDesktop = desk;
        si.dwFlags = 0x00000040; // STARTF_USESHOWWINDOW
        si.wShowWindow = 1;      // SW_SHOWNORMAL —— 在独立桌面里正常显示，用户看不到
        PROCESS_INFORMATION pi;
        if (!CreateProcessW(file, null, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref si, out pi))
        { Console.WriteLine("CREATEPROCESS_FAIL " + Marshal.GetLastWin32Error()); return 5; }
        Console.WriteLine("VLAUNCHED pid=" + pi.dwProcessId + " desk=" + desk);

        // 等窗口在该桌面出现。先按精确 pid，找不到就放宽为该桌面上任何可见有标题的
        // 窗口（新版记事本单实例，实际窗口进程可能和新建的 pid 不同）。
        IntPtr found = IntPtr.Zero;
        for (int i = 0; i < 50 && found == IntPtr.Zero; i++)
        {
            System.Threading.Thread.Sleep(100);
            for (int pass = 0; pass < 2 && found == IntPtr.Zero; pass++)
            {
                bool loose = pass == 1;
                EnumDesktopWindows(hd, delegate(IntPtr h, IntPtr l)
                {
                    if (!IsWindowVisible(h)) return true;
                    uint p; GetWindowThreadProcessId(h, out p);
                    if (!loose && p != (uint)pi.dwProcessId) return true;
                    var t = new StringBuilder(256); GetWindowTextW(h, t, 256);
                    if (t.Length == 0) return true;
                    found = h; return false;
                }, IntPtr.Zero);
            }
        }
        if (found == IntPtr.Zero) { Console.WriteLine("VWINDOW 0 (窗口未出现)"); return 4; }
        Console.WriteLine("VWINDOW " + found);
        return 0;
    }

    // 列出独立桌面上的可见窗口，格式和 wins 一致。
    static int VWins(string[] a)
    {
        string desk = a.Length > 1 ? a[1] : "AgentDesk";
        IntPtr hd = OpenDesktopW(desk, 0, false, DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS | DESKTOP_ENUMERATE);
        if (hd == IntPtr.Zero) { Console.WriteLine("VDESK_OPENFAIL " + Marshal.GetLastWin32Error()); return 6; }
        SetThreadDesktop(hd); // 跨桌面读窗口属性必须先切过去
        var sb = new StringBuilder();
        EnumDesktopWindows(hd, delegate(IntPtr h, IntPtr l)
        {
            if (!IsWindowVisible(h)) return true;
            int len = GetWindowTextLengthW(h);
            if (len == 0) return true;
            RECT r; GetWindowRect(h, out r);
            if (r.Right - r.Left <= 0 || r.Bottom - r.Top <= 0) return true;
            var t = new StringBuilder(len + 2); GetWindowTextW(h, t, t.Capacity);
            var cn = new StringBuilder(256); GetClassNameW(h, cn, 256);
            sb.AppendLine(h.ToInt64() + "\t" + (r.Right - r.Left) + "x" + (r.Bottom - r.Top) + "\t@" + r.Left + "," + r.Top + "\t" + cn + "\t" + t);
            return true;
        }, IntPtr.Zero);
        Console.Write(sb.ToString());
        return 0;
    }

    // 按窗口句柄关掉它所属的进程，用来清理独立桌面里遗留的程序。
    static int CloseApp(string[] a)
    {
        IntPtr h = H(a[1]);
        uint pid; GetWindowThreadProcessId(h, out pid);
        if (pid == 0) { Console.WriteLine("NOPID"); return 1; }
        try
        {
            var p = System.Diagnostics.Process.GetProcessById((int)pid);
            p.CloseMainWindow();
            if (!p.WaitForExit(2000)) p.Kill();
            Console.WriteLine("CLOSED pid=" + pid);
        }
        catch (Exception ex) { Console.WriteLine("CLOSEFAIL " + ex.Message); return 1; }
        return 0;
    }
}
