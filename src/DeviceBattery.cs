// DeviceBattery — 键盘 + 鼠标 双设备电量托盘监视器
// 单一可执行文件，无外部依赖（.NET Framework 4.x）
//
// 读取通道：
//   鼠标  Ninjutso Sora V3 — HID 特性报告（Feature Report，报告 ID 6，命令 0x12 读电量 / 0x11 读充电位）
//   键盘  Veekos Shine60  — Veekos 后台守护 gRPC（127.0.0.1:3814，watchDevList → 接收器 DangleCommon.keyboard.status）

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

// 让 exe 的「属性 → 详细信息」里有东西可看。分享给别人时对方至少能确认
// 这是什么程序、什么版本；全是空白的话右键属性一片空，像可疑文件。
[assembly: System.Reflection.AssemblyTitle("设备电量监控")]
[assembly: System.Reflection.AssemblyProduct("设备电量监控")]
[assembly: System.Reflection.AssemblyDescription("键盘 + 鼠标双设备电量托盘监视器")]
[assembly: System.Reflection.AssemblyVersion("1.10.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.10.0.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("1.10.0")]

// =====================================================================
//  数据模型
// =====================================================================
sealed class MsInfo
{
    public bool Ok;
    public int Percent = -1;
    public bool Charging;
    // 接收器/接口还在（能打开）。false = 被拔掉或设备不存在
    // Present=true 但 Ok=false 才是「设备休眠、接收器不回应」
    public bool Present;
}

sealed class KbInfo
{
    public bool Ok;
    public int Percent = -1;
    public bool Online;
    public bool DriverUp;
    public bool CacheEmpty;
    // 驱动里还能看到这个接收器
    public bool DanglePresent;
}

// =====================================================================
//  Win32
// =====================================================================
[StructLayout(LayoutKind.Sequential)]
struct RECT { public int Left, Top, Right, Bottom; }

[StructLayout(LayoutKind.Sequential)]
struct MONITORINFO
{
    public int cbSize;
    public RECT rcMonitor;
    public RECT rcWork;
    public uint dwFlags;
}

[StructLayout(LayoutKind.Sequential)]
struct HIDP_CAPS
{
    public ushort Usage;
    public ushort UsagePage;
    public ushort InputReportByteLength;
    public ushort OutputReportByteLength;
    public ushort FeatureReportByteLength;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
    public ushort[] Reserved;
    public ushort NumberLinkCollectionNodes;
    public ushort NumberInputButtonCaps;
    public ushort NumberInputValueCaps;
    public ushort NumberInputDataIndices;
    public ushort NumberOutputButtonCaps;
    public ushort NumberOutputValueCaps;
    public ushort NumberOutputDataIndices;
    public ushort NumberFeatureButtonCaps;
    public ushort NumberFeatureValueCaps;
    public ushort NumberFeatureDataIndices;
}

static class Native
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateFileW(string path, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr h);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_GetPreparsedData(IntPtr h, out IntPtr pp);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_FreePreparsedData(IntPtr pp);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern int HidP_GetCaps(IntPtr pp, ref HIDP_CAPS caps);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_GetFeature(IntPtr h, byte[] buf, int len);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_SetFeature(IntPtr h, byte[] buf, int len);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr h, out RECT r);

    // 判断「真正的全屏」用：最大化窗口的矩形会比屏幕大出一圈，必须排除
    [DllImport("user32.dll")]
    public static extern bool IsZoomed(IntPtr h);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);

    [DllImport("user32.dll")]
    public static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr h);

    [DllImport("user32.dll")]
    public static extern bool SetProcessDPIAware();
}

// =====================================================================
//  读取器
// =====================================================================
static class Reader
{
    public const int VidKeyboard = 0x3151;
    public const int PidDongle = 0x5026;

    const int GENERIC_READ_WRITE = unchecked((int)0xC0000000);
    const uint OPEN_EXISTING = 3;
    const uint FILE_SHARE_RW = 3;
    const string HidClassGuid = "{4d1e55b2-f16f-11cf-88cb-001111000030}";
    const string MouseInterfaceTag = "vid_093a&pid_eb02&mi_02&col06";
    const string MouseVidPidTag = "vid_093a&pid_eb02";

    // ---------------- 鼠标 ----------------
    public static string LastMouseError = "";
    public static string LastMouseHex = "";
    public static string LastChgHex = "";

    // 接口路径与报文长度缓存。
    // 以前每轮都枚举一遍 HID 设备类注册表（几十个子键、每个还 ToLowerInvariant 一次），
    // 12 秒来一次纯属白烧 CPU 和分配。句柄打不开时自动失效，下次重扫。
    static string mousePath;
    static int mouseLen = 16;
    static bool mouseLenKnown;

    // tries：一次读不到数时连试几次。已经确认断线后只试 1 次，
    // 免得接收器指示灯一直闪。
    public static MsInfo ReadMouse(int tries)
    {
        MsInfo r = new MsInfo();
        IntPtr h = IntPtr.Zero;
        try
        {
            h = OpenMouse(r);
            if (h == IntPtr.Zero) return r;

            byte[] buf = new byte[mouseLen];
            int percent = -1;
            StringBuilder trace = new StringBuilder();
            for (int i = 0; i < tries && percent < 0; i++)
            {
                bool sent, got;
                bool ok = Ask(h, 0x12, buf, 120, out sent, out got);
                trace.Append("|set=" + sent + ",get=" + got + ",b1=" + buf[1] + ",b8=" + buf[8]);
                LastMouseHex = Hex(buf, 16);
                // 鼠标关机时接收器回全零（b1=0），这里认 b1 必须是 0x12 才算有效
                if (ok) percent = buf[8];
            }
            LastMouseError = "len=" + mouseLen + trace;
            if (percent < 0) return r;

            bool charging = false;
            {
                bool sent, got;
                Ask(h, 0x11, buf, 120, out sent, out got);
                LastChgHex = "get=" + got + " [" + Hex(buf, 16) + "]";
                if (got && buf[1] == 0x11) charging = buf[8] != 0;
            }

            r.Ok = true;
            r.Percent = percent;
            r.Charging = charging;
            return r;
        }
        catch (Exception ex)
        {
            LastMouseError = ex.GetType().Name + " " + ex.Message;
            return r;
        }
        finally { if (h != IntPtr.Zero) Native.CloseHandle(h); }
    }

    // 发一条命令、读回响应。设备正常几毫秒就回，没必要固定睡 60ms 再读：
    // 每 8ms 探一次、最多等 120ms，一轮能省下 ~100ms，也顺带兼容「慢一点才回」的情况。
    static bool Ask(IntPtr h, byte cmd, byte[] buf, int waitMs, out bool sent, out bool got)
    {
        byte[] req = new byte[mouseLen];
        req[0] = 6; req[1] = cmd; req[4] = 1;
        sent = Native.HidD_SetFeature(h, req, req.Length);

        DateTime t0 = DateTime.Now;
        while (true)
        {
            Array.Clear(buf, 0, buf.Length);
            buf[0] = 6;
            got = Native.HidD_GetFeature(h, buf, buf.Length);
            if ((got && buf[1] == cmd) ||
                (DateTime.Now - t0).TotalMilliseconds >= waitMs) break;
            Thread.Sleep(8);
        }
        return got && buf[1] == cmd;
    }

    static string Hex(byte[] b, int max)
    {
        int n = b.Length < max ? b.Length : max;
        StringBuilder hx = new StringBuilder(n * 3);
        for (int i = 0; i < n; i++)
        {
            if (i > 0) hx.Append(' ');
            hx.Append(b[i].ToString("X2"));
        }
        return hx.ToString();
    }

    // 打开鼠标的厂商接口。路径命中缓存就不再查注册表；打不开说明拓扑变了，
    // 清掉缓存重扫一次（拔插后第一次读就能自愈）。
    static IntPtr OpenMouse(MsInfo r)
    {
        if (mousePath != null)
        {
            IntPtr h = Native.CreateFileW(mousePath, unchecked((uint)GENERIC_READ_WRITE),
                                         FILE_SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.ToInt64() != -1) { r.Present = true; return h; }
            mousePath = null;
            LastMouseError = "缓存路径失效 err=" + Marshal.GetLastWin32Error();
        }

        string iface = FindMouseInterface();
        if (iface == null) { LastMouseError = "找不到鼠标 HID 接口"; return IntPtr.Zero; }
        LastMouseError = "iface=" + iface;

        string dev = @"\\?\" + iface.Replace("##?#", "");
        IntPtr h2 = Native.CreateFileW(dev, unchecked((uint)GENERIC_READ_WRITE),
                                      FILE_SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h2.ToInt64() == -1)
        {
            LastMouseError = "打开失败 err=" + Marshal.GetLastWin32Error();
            return IntPtr.Zero;
        }

        mousePath = dev;
        r.Present = true;
        if (!mouseLenKnown) ReadMouseCaps(h2);   // 只在真正重新连上时问一次报文长度
        return h2;
    }

    static void ReadMouseCaps(IntPtr h)
    {
        IntPtr pp;
        if (!Native.HidD_GetPreparsedData(h, out pp)) return;
        try
        {
            HIDP_CAPS caps = new HIDP_CAPS();
            caps.Reserved = new ushort[17];
            Native.HidP_GetCaps(pp, ref caps);   // 返回 NTSTATUS，非 0 时 caps 也是安全的默认值
            if (caps.FeatureReportByteLength > mouseLen &&
                caps.FeatureReportByteLength < 4096)
            {
                mouseLen = caps.FeatureReportByteLength;
                mouseLenKnown = true;
            }
        }
        finally { Native.HidD_FreePreparsedData(pp); }
    }

    static string FindMouseInterface()
    {
        try
        {
            using (RegistryKey root = Registry.LocalMachine.OpenSubKey(
                       @"SYSTEM\CurrentControlSet\Control\DeviceClasses\" + HidClassGuid))
            {
                if (root == null) return null;
                string[] names = root.GetSubKeyNames();

                // 首选：厂商定义的 col06 接口
                foreach (string n in names)
                    if (n.IndexOf(MouseInterfaceTag, StringComparison.OrdinalIgnoreCase) >= 0) return n;

                // 退路：同 VID/PID 的任一带特性报告的接口
                foreach (string n in names)
                    if (n.IndexOf(MouseVidPidTag, StringComparison.OrdinalIgnoreCase) >= 0) return n;
            }
        }
        catch { }
        return null;
    }

    // ---------------- 驱动通道 ----------------
    // 驱动是单线程的，扫描时可能晚一两百毫秒才 accept。
    // 只试一次会把「驱动正在忙」误判成「驱动未运行」，所以给两次机会。
    public static bool PortReady() { return PortProbe(2, 350, 1000, 100); }

    // 只探一次，给 ReadKeyboard 用（DoWork 里已经完整探过一轮，不再重复两次重试）
    public static bool PortReadyOnce() { return PortProbe(1, 350, 350, 0); }

    // 两个原本复制粘贴的探测合并成一份：次数 / 首次超时 / 后续超时 / 重试间隔
    static bool PortProbe(int tries, int firstMs, int laterMs, int pauseMs)
    {
        for (int i = 0; i < tries; i++)
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect("127.0.0.1", 3814, null, null);
                    // AsyncWaitHandle 是真正的内核句柄，用完必须 Dispose。
                    // 以前直接 ar.AsyncWaitHandle.WaitOne(...) 就扔了，每轮漏 3~5 个句柄，
                    // 实测 15 个/分钟 —— 挂机十几个小时会把进程句柄额度耗光。
                    using (WaitHandle wh = ar.AsyncWaitHandle)
                        if (wh.WaitOne(i == 0 ? firstMs : laterMs, false))
                        {
                            c.EndConnect(ar);
                            if (c.Connected) return true;
                        }
                }
            }
            catch { }
            if (pauseMs > 0) Thread.Sleep(pauseMs);
        }
        return false;
    }

    public static bool EnsureDriver(int waitMs)
    {
        if (PortReady()) return true;
        try
        {
            string exe = Path.Combine(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Veekos Driver v4"), "iot_driver_v223.exe");
            if (!File.Exists(exe)) return false;

            ProcessStartInfo psi = new ProcessStartInfo(exe);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WorkingDirectory = Path.GetDirectoryName(exe);
            Process.Start(psi);

            // 用单次探测轮询：完整探测一次要 1.35 秒，会把 waitMs 撑成好几倍
            int waited = 0;
            while (waited < waitMs)
            {
                Thread.Sleep(250);
                waited += 250;
                if (PortReadyOnce()) return true;
            }
        }
        catch { }
        return PortReadyOnce();
    }

    public static void StartWirelessLoop()
    {
        // WirelessLoopStatus { bool lock } —— lock=false 才是「开始轮询」
        try { Post("changeWirelessLoopStatus", new byte[] { 0x08, 0x00 }, 600); }
        catch { }
    }

    public static KbInfo ReadKeyboard() { return ReadKeyboard(false); }

    // portReady 由调用方传进来，避免每轮重复做两次 TCP 探测（省 1~2 秒）
    public static KbInfo ReadKeyboard(bool portReady)
    {
        KbInfo r = new KbInfo();
        r.DriverUp = portReady || PortReadyOnce();
        if (!r.DriverUp) return r;

        byte[] raw = null;
        try { raw = Post("watchDevList", new byte[0], 1200); }
        catch { }
        if (raw == null || raw.Length == 0) { r.CacheEmpty = true; return r; }

        List<byte[]> msgs = GrpcFrames(raw);
        int bestBat = -1;
        bool bestOn = false;
        bool sawDevice = false;
        bool sawDongle = false;

        foreach (byte[] m in msgs)
        {
            foreach (Fld f1 in Proto.Parse(m))
            {
                if (f1.Num != 1 || f1.Wire != 2) continue;
                sawDevice = true;
                foreach (Fld f2 in Proto.Parse(f1.Bytes))
                {
                    if (f2.Wire != 2) continue;

                    if (f2.Num == 1)
                    {
                        // 独立设备分支 Device { battery=5, is_online=6 }
                        int bat = -1; bool on = false;
                        foreach (Fld f3 in Proto.Parse(f2.Bytes))
                        {
                            if (f3.Num == 5) bat = (int)f3.Varint;
                            else if (f3.Num == 6) on = f3.Varint != 0;
                        }
                        if (bat >= 0 && bat <= 100) { bestBat = bat; bestOn = on; }
                    }
                    else if (f2.Num == 2)
                    {
                        // 接收器分支 DangleCommon { keyboard=1, path=3, vid=7, pid=8 }
                        // 一遍扫完：判断是不是键盘槽、顺手把 status 子消息取出来。
                        // 以前把同一段字节 Parse 两次（连子数组都复制两次），纯属重复劳动。
                        bool isKeyboardSlot = false;
                        byte[] kbSlot = null;
                        foreach (Fld f3 in Proto.Parse(f2.Bytes))
                        {
                            if (f3.Wire != 2) continue;     // vid / pid 是 varint，不用管
                            if (f3.Num == 1) { isKeyboardSlot = true; kbSlot = f3.Bytes; }
                            // f3.Num == 2 是接收器里的鼠标槽，这里不关心
                        }
                        if (!isKeyboardSlot) continue;
                        sawDongle = true;
                        if (kbSlot == null) continue;

                        foreach (Fld f4 in Proto.Parse(kbSlot))
                        {
                            // DangleStatus { oneof { empty=1 | status=2 } }
                            if (f4.Wire != 2 || f4.Num != 2) continue;
                            int bat = -1; bool on = false;
                            foreach (Fld f5 in Proto.Parse(f4.Bytes))
                            {
                                if (f5.Num == 1) bat = (int)f5.Varint;
                                else if (f5.Num == 2) on = f5.Varint != 0;
                            }
                            if (bat >= 0 && bat <= 100) { bestBat = bat; bestOn = on; }
                        }
                    }
                }
            }
        }

        r.DanglePresent = sawDevice || sawDongle;

        if (bestBat >= 0)
        {
            r.Ok = true;
            r.Percent = bestBat;
            r.Online = bestOn;
        }
        else
        {
            r.CacheEmpty = true;
        }
        if (!sawDevice && !sawDongle) r.CacheEmpty = true;
        return r;
    }

    // ---------------- gRPC over HTTP/1.1 ----------------
    static byte[] Post(string method, byte[] payload, int timeoutMs)
    {
        using (TcpClient c = new TcpClient())
        {
            IAsyncResult ar = c.BeginConnect("127.0.0.1", 3814, null, null);
            bool connected;
            using (WaitHandle wh = ar.AsyncWaitHandle)   // 同样必须 Dispose，否则每轮漏一张句柄
                connected = wh.WaitOne(400, false);
            if (!connected) return null;
            c.EndConnect(ar);

            MemoryStream body = new MemoryStream();
            body.WriteByte(0);
            int n = payload.Length;
            body.WriteByte((byte)((n >> 24) & 0xFF));
            body.WriteByte((byte)((n >> 16) & 0xFF));
            body.WriteByte((byte)((n >> 8) & 0xFF));
            body.WriteByte((byte)(n & 0xFF));
            body.Write(payload, 0, payload.Length);

            string hdr = "POST /driver.DriverGrpc/" + method + " HTTP/1.1\r\n" +
                         "Host: 127.0.0.1:3814\r\n" +
                         "Content-Type: application/grpc-web+proto\r\n" +
                         "Accept: application/grpc-web+proto\r\n" +
                         "X-Grpc-Web: 1\r\n" +
                         "TE: trailers\r\n" +
                         "Content-Length: " + body.Length + "\r\n" +
                         "Connection: close\r\n\r\n";

            NetworkStream s = c.GetStream();
            s.ReadTimeout = timeoutMs;
            byte[] hb = Encoding.ASCII.GetBytes(hdr);
            s.Write(hb, 0, hb.Length);
            byte[] bb = body.ToArray();
            s.Write(bb, 0, bb.Length);
            s.Flush();

            MemoryStream ms = new MemoryStream();
            byte[] buf = new byte[16384];
            try
            {
                while (true)
                {
                    int got = s.Read(buf, 0, buf.Length);
                    if (got <= 0) break;
                    ms.Write(buf, 0, got);
                }
            }
            catch { }
            return ms.ToArray();
        }
    }

    static List<byte[]> GrpcFrames(byte[] raw)
    {
        List<byte[]> frames = new List<byte[]>();
        int bodyStart = 0;
        bool chunked = false;
        for (int i = 0; i + 3 < raw.Length; i++)
        {
            if (raw[i] == 13 && raw[i + 1] == 10 && raw[i + 2] == 13 && raw[i + 3] == 10)
            {
                bodyStart = i + 4;
                string head = Encoding.ASCII.GetString(raw, 0, i).ToLowerInvariant();
                chunked = head.Contains("transfer-encoding: chunked");
                break;
            }
            if (i > 4096) break;
        }

        byte[] body;
        if (bodyStart == 0) body = raw;
        else if (chunked) body = Dechunk(raw, bodyStart);
        else
        {
            body = new byte[raw.Length - bodyStart];
            Array.Copy(raw, bodyStart, body, 0, body.Length);
        }

        int q = 0;
        while (q + 5 <= body.Length)
        {
            int len = ((int)body[q + 1] << 24) | ((int)body[q + 2] << 16) | ((int)body[q + 3] << 8) | (int)body[q + 4];
            if (len < 0 || q + 5 + len > body.Length) break;
            if (len > 0)
            {
                byte[] m = new byte[len];
                Array.Copy(body, q + 5, m, 0, len);
                frames.Add(m);
            }
            q += 5 + len;
        }
        return frames;
    }

    static byte[] Dechunk(byte[] raw, int start)
    {
        MemoryStream outp = new MemoryStream();
        int p = start;
        while (p < raw.Length)
        {
            int nl = -1;
            for (int i = p; i + 1 < raw.Length; i++)
                if (raw[i] == 13 && raw[i + 1] == 10) { nl = i; break; }
            if (nl < 0) break;

            string sz = Encoding.ASCII.GetString(raw, p, nl - p).Trim();
            int semi = sz.IndexOf(';');
            if (semi >= 0) sz = sz.Substring(0, semi);
            int csz;
            if (!int.TryParse(sz, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out csz)) break;
            if (csz == 0) break;
            p = nl + 2;
            if (p + csz > raw.Length) csz = raw.Length - p;
            if (csz <= 0) break;
            outp.Write(raw, p, csz);
            p += csz + 2;
        }
        return outp.ToArray();
    }

    // ---------------- 全屏检测 ----------------
    // 目的只有一个：在用户看全屏视频 / 玩游戏时不要弹面板。
    // 注意「最大化窗口」的矩形会比屏幕大出一圈（左/上 -8，右/下 +8），
    // 如果只比较矩形就会被误判成全屏，导致点托盘图标毫无反应 —— 这里显式排除。
    static readonly string[] ShellWnd = new string[]
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW",
        "Windows.UI.Core.CoreWindow", "ApplicationManager_DesktopShellWindow"
    };

    public static bool FullscreenActive()
    {
        try { return IsFullscreenWindow(Native.GetForegroundWindow()); }
        catch { return false; }
    }

    // 判断指定窗口是否「真·全屏」（点托盘图标时要不要弹面板就看它）
    public static bool IsFullscreenWindow(IntPtr h)
    {
        try
        {
            if (h == IntPtr.Zero) return false;

            // 最大化（含贴边最大化）不算全屏 —— 它的矩形比屏幕还大一圈
            if (Native.IsZoomed(h)) return false;

            // 任务栏 / 桌面 / 开始菜单这些壳窗口不算
            StringBuilder cls = new StringBuilder(128);
            Native.GetClassNameW(h, cls, cls.Capacity);
            string c = cls.ToString();
            foreach (string s in ShellWnd)
                if (string.Equals(c, s, StringComparison.OrdinalIgnoreCase)) return false;

            RECT r;
            if (!Native.GetWindowRect(h, out r)) return false;

            // 用窗口所在那块显示器比较，多屏时不会被主屏尺寸干扰
            IntPtr mon = Native.MonitorFromWindow(h, 2 /*MONITOR_DEFAULTTONEAREST*/);
            MONITORINFO mi = new MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
            if (mon == IntPtr.Zero || !Native.GetMonitorInfo(mon, ref mi)) return false;

            RECT b = mi.rcMonitor;
            return r.Left <= b.Left && r.Top <= b.Top && r.Right >= b.Right && r.Bottom >= b.Bottom;
        }
        catch { return false; }
    }

    // 只在 --diag / --fsprobe 里用：把窗口的真实信息写出来，方便排查判定错误
    public static string DescribeWindow(IntPtr h)
    {
        try
        {
            if (h == IntPtr.Zero) return "none";
            StringBuilder cls = new StringBuilder(128);
            Native.GetClassNameW(h, cls, cls.Capacity);
            StringBuilder tit = new StringBuilder(128);
            Native.GetWindowTextW(h, tit, tit.Capacity);
            RECT r;
            Native.GetWindowRect(h, out r);
            IntPtr mon = Native.MonitorFromWindow(h, 2);
            MONITORINFO mi = new MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
            Native.GetMonitorInfo(mon, ref mi);
            return string.Format("hwnd={0} cls={1} title='{2}' rect={3},{4},{5},{6} zoomed={7} mon={8},{9},{10},{11} full={12}",
                h, cls, tit, r.Left, r.Top, r.Right, r.Bottom, Native.IsZoomed(h),
                mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom,
                IsFullscreenWindow(h));
        }
        catch (Exception ex) { return "err " + ex.Message; }
    }
}

// =====================================================================
//  Protobuf 最小解析
// =====================================================================
sealed class Fld
{
    public int Num;
    public int Wire;
    public ulong Varint;
    public byte[] Bytes;
}

static class Proto
{
    public static List<Fld> Parse(byte[] b)
    {
        List<Fld> list = new List<Fld>();
        if (b == null) return list;
        int i = 0;
        while (i < b.Length)
        {
            ulong key;
            if (!Varint(b, ref i, out key)) break;
            Fld f = new Fld();
            f.Num = (int)(key >> 3);
            f.Wire = (int)(key & 7);
            if (f.Wire == 0)
            {
                ulong v;
                if (!Varint(b, ref i, out v)) break;
                f.Varint = v;
            }
            else if (f.Wire == 2)
            {
                ulong len;
                if (!Varint(b, ref i, out len)) break;
                int n = (int)len;
                if (n < 0 || i + n > b.Length) break;
                f.Bytes = new byte[n];
                Array.Copy(b, i, f.Bytes, 0, n);
                i += n;
            }
            else if (f.Wire == 5) { i += 4; }
            else if (f.Wire == 1) { i += 8; }
            else break;
            list.Add(f);
        }
        return list;
    }

    static bool Varint(byte[] b, ref int i, out ulong v)
    {
        v = 0;
        int shift = 0;
        while (i < b.Length && shift < 64)
        {
            byte x = b[i++];
            v |= (ulong)(x & 0x7F) << shift;
            if ((x & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }
}

// =====================================================================
//  历史记录（趋势 + 1 小时变化）
// =====================================================================
sealed class HistRow
{
    public DateTime T;
    public string Dev;
    public int Lvl;
}

// =====================================================================
//  数据目录
//  以前放在 %LOCALAPPDATA%\DeviceBattery（C 盘）。现在跟 exe 放一起：
//  <exe 所在目录>\data\ —— 整个文件夹搬到哪，数据就跟到哪，C 盘不再留东西。
//  exe 目录不可写时（比如被塞进 Program Files）才退回 %LOCALAPPDATA%。
// =====================================================================
static class Store
{
    static string dir;

    public static string Dir { get { return dir ?? (dir = Pick()); } }

    public static string PathOf(string name) { return System.IO.Path.Combine(Dir, name); }

    static string Pick()
    {
        string beside = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data");
        if (Usable(beside)) return beside;
        string back = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceBattery");
        Usable(back);
        return back;
    }

    // 真写一个小文件试探。只 CreateDirectory 不够 —— Program Files 下面
    // 能建目录、却写不进文件，那种情况必须退回 AppData，否则整个程序静默不存盘。
    static bool Usable(string d)
    {
        try
        {
            Directory.CreateDirectory(d);
            string probe = Path.Combine(d, ".write-test");
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    // 换位置后第一次启动：把 C 盘那份搬过来。
    // 不搬的话升级完打开统计窗是空的，看起来像数据全丢了。
    // 只碰自己认识的这几个文件名，搬完删掉源文件，C 盘不留副本。
    public static void Migrate()
    {
        try
        {
            string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceBattery");
            if (!Directory.Exists(old)) return;

            string dst = Dir;
            if (string.Equals(Path.GetFullPath(old), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase)) return;

            string[] names = new string[] { "history.csv", "stats.csv", "trace.log", "error.log" };
            for (int i = 0; i < names.Length; i++)
            {
                string s = Path.Combine(old, names[i]);
                if (!File.Exists(s)) continue;
                string d = Path.Combine(dst, names[i]);
                try
                {
                    if (!File.Exists(d)) File.Copy(s, d, false);
                    File.Delete(s);
                }
                catch { }
            }
            try
            {
                if (Directory.GetFileSystemEntries(old).Length == 0) Directory.Delete(old);
            }
            catch { }
        }
        catch { }
    }
}

sealed class History
{
    // 保留 7 天：这里只服务面板那根 6 小时趋势线和「这一小时涨跌」，
    // 要密不要长。长期数据（120 天）在 StatsStore 里，单独一个文件。
    // 7 天 ≈ 每天 360 条/设备 × 2 台 × 7 天 ≈ 5000 行，内存不到 300KB。
    public const int Days = 7;
    const int MaxRows = 9000;

    public readonly List<HistRow> Rows = new List<HistRow>();
    readonly string file;
    readonly object gate = new object();
    // 攒够再一次性写盘：原来每条都开关一次文件，撞上杀软扫描会卡住 UI 线程
    readonly List<string> buf = new List<string>();
    // 每台设备最后一条记录：以前 Append 要倒着扫最多 3000 行找「上次同设备的值」，
    // 现在直接查表。行的裁剪（>3000 删最旧）时同步清理。
    readonly Dictionary<string, HistRow> lastByDev = new Dictionary<string, HistRow>();
    System.Threading.Timer flush;

    public History()
    {
        file = Store.PathOf("history.csv");
        flush = new System.Threading.Timer(delegate (object s) { Flush(); }, null, 5000, 5000);
    }

    public string FilePath { get { return file; } }

    public void Load()
    {
        lock (gate)
        {
            try
            {
                if (!File.Exists(file)) return;
                string[] lines = File.ReadAllLines(file);
                DateTime cut = DateTime.Now.AddDays(-Days);
                foreach (string ln in lines)
                {
                    string[] p = ln.Split(',');
                    if (p.Length < 3) continue;
                    DateTime t;
                    int lv;
                    if (!DateTime.TryParseExact(p[0], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                                                DateTimeStyles.None, out t)) continue;
                    if (!int.TryParse(p[1], out lv)) continue;
                    if (t < cut) continue;
                    HistRow r = new HistRow();
                    r.T = t; r.Lvl = lv; r.Dev = p[2];
                    Rows.Add(r);
                    lastByDev[r.Dev] = r;
                }

                // 原来只裁剪内存、磁盘文件永远只增不减：跑几个月会涨到几 MB，
                // 每次启动都要全量读一遍。这里顺手把 3 天以前的旧行真正从磁盘删掉。
                long len = 0;
                try { len = new FileInfo(file).Length; } catch { }
                if (Rows.Count < lines.Length || len > 512 * 1024) Compact();
            }
            catch { }
        }
    }

    // 重写整个文件（先写临时文件再替换，避免写到一半断电把历史弄没）
    void Compact()
    {
        try
        {
            string tmp = file + ".tmp";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < Rows.Count; i++)
                sb.AppendFormat("{0:yyyy-MM-dd HH:mm:ss},{1},{2}\r\n", Rows[i].T, Rows[i].Lvl, Rows[i].Dev);
            File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
            if (File.Exists(file)) File.Replace(tmp, file, null);
            else File.Move(tmp, file);
        }
        catch { }
    }

    public void Append(string dev, int lvl)
    {
        if (lvl < 0) return;
        lock (gate)
        {
            HistRow last;
            lastByDev.TryGetValue(dev, out last);

            DateTime now = DateTime.Now;
            if (last != null && last.Lvl == lvl && (now - last.T).TotalMinutes < 4) return;

            HistRow r = new HistRow();
            r.T = now; r.Dev = dev; r.Lvl = lvl;
            Rows.Add(r);
            lastByDev[dev] = r;

            // 一次 RemoveRange 代替逐条 RemoveAt(0)：后者每条都要搬整个 List，9000 行时很亏
            int over = Rows.Count - MaxRows;
            if (over > 0)
            {
                for (int k = 0; k < over; k++)
                {
                    HistRow old = Rows[k];
                    // 被裁掉的那条如果正是某设备的最新记录，索引也要一起失效
                    HistRow cur;
                    if (lastByDev.TryGetValue(old.Dev, out cur) && cur == old) lastByDev.Remove(old.Dev);
                }
                Rows.RemoveRange(0, over);
            }
            buf.Add(string.Format("{0:yyyy-MM-dd HH:mm:ss},{1},{2}\r\n", now, lvl, dev));
            if (buf.Count >= 16) WriteBuf();
        }
    }

    // 只做一次文件追加（调用方必须已持有 gate）
    void WriteBuf()
    {
        if (buf.Count == 0) return;
        try { File.AppendAllText(file, string.Concat(buf.ToArray()), Encoding.UTF8); }
        catch { }
        buf.Clear();
    }

    // 退出 / 定时落盘
    public void Flush()
    {
        lock (gate) { try { WriteBuf(); } catch { } }
    }

    public bool RoseRecently(string dev, int minutes)
    {
        lock (gate)
        {
            DateTime cut = DateTime.Now.AddMinutes(-minutes);
            int first = int.MinValue;
            int max = int.MinValue;
            int last = int.MinValue;
            // 行是按时间追加的，从尾部往前扫到窗口边界就停，不用每次扫满 3000 行
            for (int i = Rows.Count - 1; i >= 0; i--)
            {
                HistRow r = Rows[i];
                if (r.T < cut) break;
                if (r.Dev != dev) continue;
                if (last == int.MinValue) last = r.Lvl;
                first = r.Lvl;                 // 继续往前，最后留下的就是窗口内最早的一条
                if (r.Lvl > max) max = r.Lvl;
            }
            // 要求窗口末尾仍比起点高至少 3 个点：涨上去又掉回来的毛刺不算充电
            return first != int.MinValue && last - first >= 3;
        }
    }

    public int Delta1h(string dev, int cur)
    {
        if (cur < 0) return int.MinValue;
        lock (gate)
        {
            DateTime cut = DateTime.Now.AddHours(-1);
            DateTime needBefore = DateTime.Now.AddMinutes(-20);
            HistRow oldest = null;
            for (int i = Rows.Count - 1; i >= 0; i--)
            {
                HistRow r = Rows[i];
                if (r.T < cut) break;
                if (r.Dev == dev) oldest = r;
            }
            if (oldest == null) return int.MinValue;
            if (oldest.T > needBefore) return int.MinValue; // 历史太短，不给出误导性结论
            return cur - oldest.Lvl;
        }
    }

    // 全量快照：只给 StatsStore 首次补种用，正序交出
    public List<HistRow> Snapshot()
    {
        List<HistRow> outp = new List<HistRow>();
        lock (gate)
        {
            for (int i = 0; i < Rows.Count; i++)
            {
                HistRow r = Rows[i];
                HistRow c = new HistRow();
                c.T = r.T; c.Dev = r.Dev; c.Lvl = r.Lvl;
                outp.Add(c);
            }
        }
        return outp;
    }

    public List<PointF> Series(string dev, int hours, int max)    {
        List<PointF> pts = new List<PointF>();
        lock (gate)
        {
            DateTime cut = DateTime.Now.AddHours(-hours);
            int start = Rows.Count;
            while (start > 0 && Rows[start - 1].T >= cut) start--;

            int count = 0;
            for (int i = start; i < Rows.Count; i++)
                if (Rows[i].Dev == dev) count++;
            if (count < 3) return pts;

            HistRow first = null, last = null;
            for (int i = start; i < Rows.Count; i++)
                if (Rows[i].Dev == dev) { first = Rows[i]; break; }
            for (int i = Rows.Count - 1; i >= start; i--)
                if (Rows[i].Dev == dev) { last = Rows[i]; break; }
            if (first == null || last == null) return pts;
            if ((last.T - first.T).TotalSeconds < 120) return pts;

            int step = count > max ? (int)Math.Ceiling(count / (double)max) : 1;
            int k = 0;
            for (int i = start; i < Rows.Count; i++)
            {
                HistRow r = Rows[i];
                if (r.Dev != dev) continue;
                if (k++ % step == 0)
                    pts.Add(new PointF((float)(r.T - first.T).TotalSeconds, r.Lvl));
            }
            pts.Add(new PointF((float)(last.T - first.T).TotalSeconds, last.Lvl));
        }
        return pts;
    }
}

// =====================================================================
//  长期统计库（单独文件 stats.csv）
//  history.csv 是面板用的原始采样：7 天、稠密（最快每 4 分钟一条），
//  它要回答的是「这一小时涨了还是跌了」，所以宁可多存。
//  统计窗口要看一个月的续航，跟着稠密采样一起存就是白占空间 ——
//  电量不变的那段时间画出来是一条水平线，多存一行没有任何信息量。
//  所以单开一个文件，只记关键文本数据，三列：时刻, 电量, 设备。
//  落盘规则：电量真的变了就记一条；连续 6 小时没变也补一条心跳 ——
//  没有心跳就分不清「一直没变」和「这段时间根本没在跑」，
//  续航也算不出来（一段平线到底持续了多久必须知道）。
//  120 天实测几千行、200KB 以内，打开统计窗时整份读进内存。
// =====================================================================
sealed class StatsStore
{
    public const int Days = 120;              // 保留多久
    public const double HeartbeatHours = 6;   // 电量不变时的心跳间隔
    const double ThinGapHours = 2;            // 读旧文件时的抽稀阈值
    const long MaxFileBytes = 512 * 1024;     // 超过就重写一遍（丢掉过期行）

    public readonly List<HistRow> Rows = new List<HistRow>();
    readonly string file;
    readonly object gate = new object();
    readonly List<string> buf = new List<string>();
    readonly Dictionary<string, HistRow> lastByDev = new Dictionary<string, HistRow>();
    int rev;                                  // 行集变化次数：统计窗据此跳过无意义的重算
    System.Threading.Timer flush;

    public StatsStore()
    {
        file = Store.PathOf("stats.csv");
        flush = new System.Threading.Timer(delegate (object s) { Flush(); }, null, 5000, 5000);
    }

    public string FilePath { get { return file; } }
    public int Rev { get { lock (gate) { return rev; } } }

    public void Load(History hist)
    {
        lock (gate)
        {
            bool dirty = false;
            try
            {
                if (File.Exists(file))
                {
                    DateTime cut = DateTime.Now.AddDays(-Days);
                    foreach (string ln in File.ReadAllLines(file))
                    {
                        string[] p = ln.Split(',');
                        if (p.Length < 3) continue;
                        DateTime t;
                        if (!DateTime.TryParseExact(p[0], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                                                    DateTimeStyles.None, out t)) continue;
                        int lv;
                        if (!int.TryParse(p[1], out lv) || lv < 0) continue;
                        if (t < cut) { dirty = true; continue; }
                        if (!Accept(t, p[2], lv)) dirty = true;   // 稠密数据进来会被抽稀，需要重写
                    }
                }

                // 第一次跑这个版本：拿 history.csv 里已有的采样补种。
                // 不补的话，升级当天统计窗是空的，看起来像数据全丢了。
                if (Rows.Count == 0 && hist != null)
                {
                    List<HistRow> src = hist.Snapshot();
                    src.Sort(delegate (HistRow a, HistRow b) { return a.T.CompareTo(b.T); });
                    for (int i = 0; i < src.Count; i++) Accept(src[i].T, src[i].Dev, src[i].Lvl);
                    if (Rows.Count > 0) dirty = true;
                }

                if (dirty) Compact();
            }
            catch { }
        }
    }

    // 每一条进来的记录都过这个闸门：只留「变化点」和「够久的心跳」。
    // 返回 false 表示被抽掉了（调用方据此决定要不要重写文件）。
    bool Accept(DateTime t, string dev, int lvl)
    {
        dev = dev.Trim();
        HistRow last;
        if (lastByDev.TryGetValue(dev, out last) &&
            last.Lvl == lvl && (t - last.T).TotalHours < ThinGapHours) return false;

        HistRow r = new HistRow();
        r.T = t; r.Dev = dev; r.Lvl = lvl;
        Rows.Add(r);
        lastByDev[dev] = r;
        rev++;
        return true;
    }

    public void Append(string dev, int lvl)
    {
        if (lvl < 0) return;
        lock (gate)
        {
            DateTime now = DateTime.Now;
            HistRow last;
            lastByDev.TryGetValue(dev, out last);
            if (last != null && last.Lvl == lvl && (now - last.T).TotalHours < HeartbeatHours) return;

            HistRow r = new HistRow();
            r.T = now; r.Dev = dev; r.Lvl = lvl;
            Rows.Add(r);
            lastByDev[dev] = r;
            buf.Add(Fmt(now, lvl, dev));
            if (buf.Count >= 8) WriteBuf();
            rev++;

            Trim();
        }
    }

    // 丢掉内存里超过保留期的行。lastByDev 指向每台设备最新的行，
    // 从头部删永远碰不到它，不用跟着维护。
    void Trim()
    {
        if (Rows.Count == 0) return;
        DateTime cut = DateTime.Now.AddDays(-Days);
        int rm = 0;
        while (rm < Rows.Count && Rows[rm].T < cut) rm++;
        if (rm > 0) { Rows.RemoveRange(0, rm); rev++; }
    }

    static string Fmt(DateTime t, int lvl, string dev)
    {
        return string.Format("{0:yyyy-MM-dd HH:mm:ss},{1},{2}\r\n", t, lvl, dev);
    }

    // 调用方必须已持有 gate
    void WriteBuf()
    {
        if (buf.Count == 0) return;
        try
        {
            File.AppendAllText(file, string.Concat(buf.ToArray()), Encoding.UTF8);
            buf.Clear();
            long len = 0;
            try { len = new FileInfo(file).Length; } catch { }
            // 文件里还留着 120 天以前的旧行（内存早删了，磁盘只在重写时才缩小）
            if (len > MaxFileBytes) Compact();
        }
        catch { buf.Clear(); }
    }

    void Compact()
    {
        try
        {
            string tmp = file + ".tmp";
            StringBuilder sb = new StringBuilder(Rows.Count * 26);
            for (int i = 0; i < Rows.Count; i++) sb.Append(Fmt(Rows[i].T, Rows[i].Lvl, Rows[i].Dev));
            File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
            if (File.Exists(file)) File.Replace(tmp, file, null);
            else File.Move(tmp, file);
        }
        catch { }
    }

    public void Flush()
    {
        lock (gate) { try { WriteBuf(); } catch { } }
    }

    // 统计窗用：把时间窗内的样本复制出来交给 UI 线程算，别一直占着锁。
    // 窗口左边界之前顺手带一条同设备的锚点，曲线才能从左边界的正确高度接进来。
    public List<HistRow> Copy(string dev, double hours)
    {
        List<HistRow> outp = new List<HistRow>();
        lock (gate)
        {
            DateTime cut = DateTime.Now.AddHours(-hours);
            int n = Rows.Count;
            int lo = 0, hi = n - 1, idx = n;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (Rows[mid].T >= cut) { idx = mid; hi = mid - 1; }
                else lo = mid + 1;
            }

            int anchor = -1;
            for (int i = idx - 1; i >= 0 && i >= idx - 40; i--)
                if (Rows[i].Dev == dev) { anchor = i; break; }

            for (int i = anchor >= 0 ? anchor : idx; i < n && i >= 0; i++)
            {
                HistRow r = Rows[i];
                if (r.Dev != dev) continue;
                HistRow c = new HistRow();
                c.T = r.T; c.Dev = r.Dev; c.Lvl = r.Lvl;
                outp.Add(c);
            }
        }
        return outp;
    }

    // 这台设备在库里一共跨了多少小时（最早一条到最新一条）。
    // 统计窗打开时按它挑默认时间范围：只有 3 天数据就默认 3 天，
    // 不然默认拉一个 7 天的窗口，左半边全是空白，看着像图坏了。
    public double SpanHours(string dev)
    {
        lock (gate)
        {
            DateTime f = DateTime.MinValue, l = DateTime.MinValue;
            for (int i = 0; i < Rows.Count; i++)
            {
                if (Rows[i].Dev != dev) continue;
                if (f == DateTime.MinValue) f = Rows[i].T;
                l = Rows[i].T;
            }
            if (f == DateTime.MinValue) return 0;
            return (l - f).TotalHours;
        }
    }
}

// =====================================================================
//  一次「充电 → 用掉 → 再充电」的循环
//  历史里只有「时刻 + 电量」的采样点，续航必须从里面反推：
//  电量持续上升的一段算充电，上升到顶后到下次开始上升之间就是这段电的使用时长。
// =====================================================================
sealed class Cycle
{
    // 一次读数间断超过 8 小时就认为设备/程序离线，这段不算使用时间。
    // 统计续航、估算剩余可用、放电速率都用同一个门槛，三个数字口径一致。
    public const double MaxGapHours = 8;

    public DateTime Start;      // 观察到开始上升的时刻（充电段起点，含上升前一格基准）
    public DateTime Full;       // 上升到顶（拔线）的时刻
    public int Peak;            // 充满时的电量
    public DateTime Next;       // 下次开始充电的时刻；MinValue = 还没充过
    public int Low;             // 这段使用里跌到的最低点
    public int StartIdx, FullIdx;   // 过滤后行下标，配对算最低点/时长用

    // 实际观测到的放电时长（小时）：只累加相邻采样间隔 ≤ MaxGapHours 的时段，
    // 电脑/鼠标关机、程序没在跑的那些长空档不计。不再是「下次充电 - 上次充满」的
    // 墙上时钟 —— 那样一夜不用也算进续航，数字能虚高两三倍。
    public double UseHours;

    public bool Complete { get { return Next != DateTime.MinValue; } }

    public TimeSpan Use { get { return TimeSpan.FromHours(UseHours); } }

    // 每小时掉几个百分点
    public double Rate
    {
        get
        {
            double h = UseHours;
            return h < 0.2 ? 0 : (Peak - Low) / h;
        }
    }

    // ---- 折算到 0% 的预估续航 ----
    // 有的轮次用到 7% 就充电、有的用到 2%，直接比「已用时长」对不齐。为了让每轮
    // 续航可比，按本轮实测掉电速度把没跑完的 Low% 折算成时长，统一成「满电用到 0%」。
    // 只是估算口径，不改 Low / UseHours 这两个真实观测值，也不影响循环识别。
    // 降幅不到 20% 的轮次外推误差太大（掉 5% 折出 20 倍），不折算，直接用实测值。
    public const int MinNormDrop = 20;
    public bool Extrapolated
    {
        get { return UseHours >= 0.25 && Peak - Low >= MinNormDrop && Low > 0; }
    }
    public double EstHours
    {
        get
        {
            if (!Extrapolated) return UseHours;
            return UseHours * Peak / (Peak - Low);    // = 实测 + Low/(掉电速度)
        }
    }

    // 电量抖动过滤：键盘这类设备的上报有 ±1~2 的毛刺，单点毛刺会被误判成一次充电。
    // 只处理「小幅」波动（相邻差 ≤ 3%），真实的充放电跳变原样保留：
    //   · 三格中值：把单点凸起/凹陷抹平（50,52,50 → 50,50,50）
    //   · 单点上冲后立即回落（54,56,52）也按毛刺处理，回到前值
    // 多格持续的上涨不动，那才是真的在充电。
    public static List<HistRow> Denoise(List<HistRow> src)
    {
        int n = src == null ? 0 : src.Count;
        if (n < 2) return src;
        int[] lv = new int[n];
        for (int i = 0; i < n; i++) lv[i] = src[i].Lvl;
        int[] orig = (int[])lv.Clone();

        for (int i = 1; i < n - 1; i++)
        {
            int a = orig[i - 1], b = orig[i], c = orig[i + 1];
            if (Math.Abs(b - a) <= 3 && Math.Abs(b - c) <= 3)
            {
                int mn = Math.Min(a, Math.Min(b, c));
                int mx = Math.Max(a, Math.Max(b, c));
                lv[i] = a + b + c - mn - mx;
            }
        }
        // 单点大幅跳变（如 60 → 41 → 61）：前后两侧基本一致、中间一格偏离一大截
        // 又没在那一侧停留，是设备休眠/唤醒时读出来的坏值，不是真实掉电也不是充电。
        // 必须放在「单点上冲」之前：先把坏值拉回，才能看出旁边那格是不是被它带出来的尖刺。
        for (int i = 1; i < n - 1; i++)
        {
            int a = lv[i - 1], b = lv[i], c = lv[i + 1];
            if (Math.Abs(a - c) <= 3 && Math.Abs(b - a) >= 8 && Math.Abs(b - c) >= 8)
                lv[i] = a;
        }
        // 单点上冲后回落到前值附近（幅度 ≤ 5）：是毛刺不是充电
        for (int i = 1; i < n - 1; i++)
        {
            int a = lv[i - 1], b = lv[i], c = lv[i + 1];
            if (b > a && b > c && b - Math.Max(a, c) <= 5 && c <= a + 1)
                lv[i] = a;
        }

        bool changed = false;
        for (int i = 0; i < n; i++) if (lv[i] != orig[i]) { changed = true; break; }
        if (!changed) return src;

        List<HistRow> dst = new List<HistRow>(n);
        for (int i = 0; i < n; i++)
        {
            HistRow r = new HistRow();
            r.T = src[i].T; r.Dev = src[i].Dev;
            r.Lvl = lv[i] < 0 ? 0 : (lv[i] > 100 ? 100 : lv[i]);
            dst.Add(r);
        }
        return dst;
    }

    // 从采样点里找出所有充电段，并把相邻两段配成一次完整循环。
    // 输入应当先过 Denoise，否则键盘的毛刺会被当成充电段。
    public static List<Cycle> Detect(List<HistRow> rows)
    {
        List<Cycle> eps = new List<Cycle>();
        int n = rows == null ? 0 : rows.Count;
        if (n < 4) return eps;

        int i = 1;
        while (i < n)
        {
            while (i < n && rows[i].Lvl <= rows[i - 1].Lvl) i++;
            if (i >= n) break;

            int startIdx = i - 1;       // 上升前一格（基准电量）也算充电段起点
            int cur = i, peak = rows[i].Lvl;
            DateTime lastRise = rows[i].T;
            // 上升必须是在线观察到的（间隔 ≤ 8h）。键盘常常离线很久再醒来直接
            // 报一个高一截的数（两次读数之间根本没采样），不能把那段空档当充电。
            bool observed = (rows[i].T - rows[startIdx].T).TotalHours <= MaxGapHours;

            // 上升段。中间允许「持平 30 分钟」—— 涓流充电末期和采样间隔都会出现平台，
            // 一遇到持平就断开会把一次充电拆成好几段。真正掉电才是结束。
            while (cur + 1 < n)
            {
                HistRow nx = rows[cur + 1];
                if (nx.Lvl > rows[cur].Lvl)
                {
                    if ((nx.T - rows[cur].T).TotalHours <= MaxGapHours) observed = true;
                    cur++;
                    if (nx.Lvl > peak) peak = nx.Lvl;
                    lastRise = nx.T;
                    continue;
                }
                if (nx.Lvl == rows[cur].Lvl && (nx.T - lastRise).TotalMinutes <= 30) { cur++; continue; }
                break;
            }

            // 只涨 1~2% 不当充电：读数本身就有抖动，过滤后剩下的残余毛刺也不该成段
            if (observed && peak - rows[startIdx].Lvl >= 3)
            {
                Cycle c = new Cycle();
                c.Start = rows[startIdx].T; c.StartIdx = startIdx;
                c.Full = rows[cur].T; c.FullIdx = cur;
                c.Peak = peak;
                eps.Add(c);
            }
            i = cur + 1;
        }

        // 配对：第 k 段的「使用时长」= 第 k 段充满 → 第 k+1 段开始充电。
        // 时长只累计在线时段（间隔 ≤ 8h 的采样之间），长空档不计。
        for (int k = 0; k < eps.Count; k++)
        {
            Cycle c = eps[k];
            int stop = k + 1 < eps.Count ? eps[k + 1].StartIdx : n;
            int low = c.Peak;
            for (int j = c.FullIdx + 1; j < stop; j++)
                if (rows[j].Lvl < low) low = rows[j].Lvl;
            c.Low = low;

            int end = k + 1 < eps.Count ? eps[k + 1].StartIdx : n - 1;
            double act = 0;
            for (int j = c.FullIdx + 1; j <= end; j++)
            {
                double gap = (rows[j].T - rows[j - 1].T).TotalHours;
                if (gap > 0 && gap <= MaxGapHours) act += gap;
            }
            c.UseHours = act;

            if (k + 1 < eps.Count) c.Next = eps[k + 1].Start;
        }
        return eps;
    }
}

// =====================================================================
//  主题
// =====================================================================
sealed class Theme
{
    public bool Dark;
    public Color Bg, Card, Border, TextMain, TextSub, Track, Hover, Shadow;

    const string RegPath = @"Software\DeviceBattery";

    public static Theme Light()
    {
        Theme t = new Theme();
        t.Dark = false;
        t.Bg = Color.FromArgb(244, 246, 249);
        t.Card = Color.White;
        t.Border = Color.FromArgb(226, 231, 238);
        t.TextMain = Color.FromArgb(26, 31, 38);
        t.TextSub = Color.FromArgb(108, 118, 132);
        t.Track = Color.FromArgb(214, 222, 232);
        t.Hover = Color.FromArgb(238, 242, 247);
        t.Shadow = Color.FromArgb(60, 30, 40, 55);
        return t;
    }

    public static Theme DarkT()
    {
        Theme t = new Theme();
        t.Dark = true;
        t.Bg = Color.FromArgb(32, 34, 38);
        t.Card = Color.FromArgb(38, 41, 46);
        t.Border = Color.FromArgb(51, 55, 62);
        t.TextMain = Color.FromArgb(236, 238, 242);
        t.TextSub = Color.FromArgb(154, 161, 172);
        t.Track = Color.FromArgb(51, 55, 62);
        t.Hover = Color.FromArgb(48, 52, 58);
        t.Shadow = Color.FromArgb(90, 0, 0, 0);
        return t;
    }

    public static Theme Mix(Theme a, Theme b, float p)
    {
        Theme t = new Theme();
        t.Dark = p >= 0.5f;
        t.Bg = Lerp(a.Bg, b.Bg, p);
        t.Card = Lerp(a.Card, b.Card, p);
        t.Border = Lerp(a.Border, b.Border, p);
        t.TextMain = Lerp(a.TextMain, b.TextMain, p);
        t.TextSub = Lerp(a.TextSub, b.TextSub, p);
        t.Track = Lerp(a.Track, b.Track, p);
        t.Hover = Lerp(a.Hover, b.Hover, p);
        t.Shadow = Lerp(a.Shadow, b.Shadow, p);
        return t;
    }

    static Color Lerp(Color a, Color b, float p)
    {
        p = Math.Max(0f, Math.Min(1f, p));
        return Color.FromArgb(
            (int)(a.A + (b.A - a.A) * p),
            (int)(a.R + (b.R - a.R) * p),
            (int)(a.G + (b.G - a.G) * p),
            (int)(a.B + (b.B - a.B) * p));
    }

    public static bool LoadDark()
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath))
            {
                if (k != null)
                {
                    object v = k.GetValue("Dark");
                    if (v != null) return Convert.ToInt32(v) != 0;
                }
            }
        }
        catch { }
        // 用户没手动切过：跟随 Windows 的「应用模式」，别一上来强行深色
        return SystemPrefersDark();
    }

    static bool SystemPrefersDark()
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                       @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                if (k != null)
                {
                    object v = k.GetValue("AppsUseLightTheme");
                    if (v != null) return Convert.ToInt32(v) == 0;
                }
            }
        }
        catch { }
        return true;
    }

    public static void SaveDark(bool dark)
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RegPath))
                if (k != null) k.SetValue("Dark", dark ? 1 : 0, RegistryValueKind.DWord);
        }
        catch { }
    }

    public static Color Level(int lvl, bool charging)
    {
        if (charging) return Color.FromArgb(76, 154, 255);
        if (lvl < 0) return Color.FromArgb(140, 148, 160);
        if (lvl <= 15) return Color.FromArgb(240, 81, 75);
        if (lvl <= 35) return Color.FromArgb(245, 165, 36);
        return Color.FromArgb(62, 207, 142);
    }
}

// =====================================================================
//  图标绘制
// =====================================================================
sealed class IconCache
{
    // 用整数键：以前每次更新都要拼一个 "m|77|0" 字符串再哈希，纯属分配垃圾。
    // 范围天然有界（2 设备 × 101 档 × 充电/不充电），不需要淘汰。
    static readonly Dictionary<int, Icon> cache = new Dictionary<int, Icon>();

    public static Icon Get(bool keyboard, int pct, bool charging)
    {
        int p = pct < 0 ? -1 : (pct > 100 ? 100 : pct);
        int key = ((keyboard ? 1 : 0) << 9) | ((p + 1) << 1) | (charging ? 1 : 0);
        Icon ic;
        if (cache.TryGetValue(key, out ic)) return ic;

        int size = 32;
        using (Bitmap bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        {
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.Transparent);
                Draw(g, keyboard, pct, charging, size);
            }
            // GetHicon 拿到的是「借用」的 HICON，必须自己 DestroyIcon，否则每个电量值都漏一个。
            // 先用 FromHandle + Clone 复制出一份由 Icon 自己管理的副本，再释放原始句柄。
            IntPtr h = bmp.GetHicon();
            try
            {
                using (Icon tmp = Icon.FromHandle(h))
                    ic = (Icon)tmp.Clone();
            }
            finally
            {
                Native.DestroyIcon(h);
            }
            cache[key] = ic;
        }
        return ic;
    }

    // 图标按 16x16 的设计栅格绘制：在 32px 下正好是 2 倍整数缩放，
    // 系统缩回 16px 时不会糊；描边始终是干净的 1 格宽。
    static void Box(Graphics g, Color border, Color fill, float x, float y, float w, float h, float rad, float u)
    {
        using (GraphicsPath p = Round(new RectangleF(x * u, y * u, w * u, h * u), rad * u))
        using (SolidBrush b = new SolidBrush(border))
            g.FillPath(b, p);

        if (w > 2 && h > 2)
        {
            float ir = Math.Max(0.4f, rad - 1f) * u;
            using (GraphicsPath q = Round(new RectangleF((x + 1) * u, (y + 1) * u, (w - 2) * u, (h - 2) * u), ir))
            using (SolidBrush f = new SolidBrush(fill))
                g.FillPath(f, q);
        }
    }

    static void Cell(Graphics g, Color c, float x, float y, float w, float h, float u)
    {
        using (SolidBrush b = new SolidBrush(c)) g.FillRectangle(b, x * u, y * u, w * u, h * u);
    }

    // 圆角条（电量条）
    static void Bar(Graphics g, Color c, float x, float y, float w, float h, float u)
    {
        if (w <= 0) return;
        float rad = Math.Min(h / 2f, w / 2f) * u;
        using (GraphicsPath p = Round(new RectangleF(x * u, y * u, w * u, h * u), rad))
        using (SolidBrush b = new SolidBrush(c))
            g.FillPath(b, p);
    }

    public static void Draw(Graphics g, bool keyboard, int pct, bool charging, int size)
    {
        Color col = Theme.Level(pct, charging);
        float u = size / 16f;
        Color ink = Color.FromArgb(255, 14, 16, 20);
        Color paper = Color.White;

        SmoothingMode oldSmooth = g.SmoothingMode;
        PixelOffsetMode oldPix = g.PixelOffsetMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        if (keyboard)
        {
            // 键盘：宽扁机身 + 两排键位
            Box(g, ink, paper, 1, 4, 14, 7, 2.6f, u);
            for (int r = 0; r < 2; r++)
                for (int c = 0; c < 6; c++)
                    Cell(g, ink, 2 + c * 2, 6 + r * 2, 1, 1, u);
        }
        else
        {
            // 鼠标：竖长机身（大圆角）+ 滚轮
            Box(g, ink, paper, 5, 1, 6, 12, 3f, u);
            Cell(g, ink, 8, 3, 1, 2, u);
        }

        // 电量条
        Bar(g, Color.FromArgb(255, 104, 110, 120), 2, 13, 12, 2, u);
        if (pct >= 0)
        {
            float w = 12f * (Math.Max(0, Math.Min(100, pct)) / 100f);
            if (w < 1.2f) w = 1.2f;
            Bar(g, col, 2, 13, w, 2, u);
        }

        g.SmoothingMode = oldSmooth;
        g.PixelOffsetMode = oldPix;
    }

    public static GraphicsPath Round(RectangleF r, float rad)
    {
        GraphicsPath p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

// =====================================================================
//  详情面板
// =====================================================================
sealed class DetailPanel : Form
{
    public const int W = 400, H = 318;
    const int Pad = 8;

    readonly TrayApp app;
    readonly Timer anim;
    readonly Timer spin;      // 刷新时在按钮上转圈，给个「我真的在读」的反馈
    int spinPhase;

    // 字体在进程内复用：以前每帧 new Font（动画 60 帧/秒 × 十来个），
    // 全是在分配/释放 GDI 对象，纯浪费。
    static readonly Font FT10 = new Font("Segoe UI", 10.5f, FontStyle.Bold);
    static readonly Font FT95 = new Font("Segoe UI", 9.5f, FontStyle.Bold);
    static readonly Font FT86 = new Font("Segoe UI", 8.6f);
    static readonly Font FT8 = new Font("Segoe UI", 8f);
    static readonly Font FT78 = new Font("Segoe UI", 7.8f);
    static readonly Font FT76 = new Font("Segoe UI", 7.6f);
    static readonly Font FT75 = new Font("Segoe UI", 7.5f);
    static readonly Font FNum18 = new Font("Segoe UI", 18f, FontStyle.Bold);
    static readonly Font FNum15 = new Font("Segoe UI", 15f, FontStyle.Bold);

    // 版式是固定的，圆角路径一次做好反复用：以前每帧都要重新建 4 条路径、
    // 每个路径 4 段圆弧，30fps 下纯属白扔。这些路径全程只读，永不释放。
    const int CardLeft = Pad + 16, CardW = W - Pad * 2 - 32;
    static readonly GraphicsPath bgPath = IconCache.Round(new RectangleF(Pad, Pad, W - 2 * Pad, H - 2 * Pad), 14);
    static readonly GraphicsPath cardMsPath = IconCache.Round(new RectangleF(CardLeft, 46, CardW, 100), 11);
    static readonly GraphicsPath cardKbPath = IconCache.Round(new RectangleF(CardLeft, 154, CardW, 100), 11);

    float themeP = 1f;
    float themeTarget = 1f;

    // 充电亮带的相位（0~1 循环）。只在面板可见时由 anim 定时器推进，
    // 面板一收起就停住，不做任何后台空转 —— 关掉面板时 CPU 占用为零。
    float chargePhase;
    bool chargeRunning;   // 只用来在日志里留一条「动画开/停」的凭据

    Rectangle rcRefresh, rcCheck, rcSwitch, rcClose, rcStats;
    bool hoverRefresh, hoverCheck, hoverSwitch, hoverClose, hoverStats;
    bool dragging;
    Point dragFrom;
    DateTime shownAt = DateTime.MinValue;

    public DetailPanel(TrayApp owner)
    {
        app = owner;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.FromArgb(32, 34, 38);
        ClientSize = new Size(W, H);

        themeP = app.ThemeP;
        themeTarget = app.ThemeP;

        // 让窗口本身是圆角的：Region 裁掉四角，避免出现黑色直角块
        ApplyRegion();

        anim = new Timer();
        anim.Interval = 16;
        anim.Tick += new EventHandler(OnAnim);
        // 不在这里 Start：没有动画需求时让它保持停止，需要时由 KickAnim 拉起

        spin = new Timer();
        spin.Interval = 60;
        spin.Tick += new EventHandler(delegate (object s, EventArgs e)
        {
            if (!app.IsBusy) { spin.Stop(); spinPhase = 0; Invalidate(); return; }
            spinPhase = (spinPhase + 34) % 360;
            Invalidate();
        });
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW：由系统绘制投影
            return cp;
        }
    }

    void ApplyRegion()
    {
        // Region 会自己复制一份路径数据，之后 bgPath 照常复用
        Region old = Region;
        Region = new Region(bgPath);
        if (old != null) old.Dispose();
    }

    void KickAnim()
    {
        if (!anim.Enabled) anim.Start();
    }

    // 面板收起（点关闭 / 切走窗口）→ 动画立刻停，一帧都不再画
    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            chargePhase = 0f;
            anim.Stop();
            if (chargeRunning) { chargeRunning = false; TrayApp.Trace("charge anim stop (panel hidden)"); }
            app.OnPanelHidden();
        }
        else KickAnim();
    }

    // 数据刷新后由 TrayApp 调用：重画一次，并保证充电时动画能自己转起来
    public void NotifyDataChanged()
    {
        Invalidate();
        if (Visible && (app.MsCharging || app.KbCharging)) KickAnim();
    }

    void OnAnim(object s, EventArgs e)
    {
        bool themeWork = false;

        float diff = themeTarget - themeP;
        if (Math.Abs(diff) >= 0.006f)
        {
            // 指数缓动：16ms 一帧，约 350ms 过渡完，所有颜色都是渐变过去的
            themeP += diff * 0.22f;
            app.ThemeP = themeP;
            themeWork = true;
        }
        else if (themeP != themeTarget)
        {
            themeP = themeTarget;
            app.ThemeP = themeP;
            themeWork = true;
        }

        // 充电动画：只有面板真的在屏幕上才推进相位。
        // 没在充电、或者面板已经收起，这段完全不执行，定时器随后自行停下。
        bool chargeWork = false;
        if (Visible && (app.MsCharging || app.KbCharging))
        {
            if (!chargeRunning) { chargeRunning = true; TrayApp.Trace("charge anim start (panel visible)"); }
            // 亮带是慢速扫过，30fps 已经看不出跳帧；比 60fps 省一半绘制开销
            int fps = themeWork ? 16 : 33;
            if (anim.Interval != fps) anim.Interval = fps;
            chargePhase += anim.Interval / 2800f;   // 约 2.8 秒一轮，与帧率无关
            if (chargePhase >= 1f) chargePhase -= 1f;
            chargeWork = true;
        }
        else if (chargeRunning)
        {
            chargeRunning = false;
            TrayApp.Trace("charge anim stop (no work)");
        }

        // 主题切换需要 60fps 的顺滑，纯充电 30fps 就够
        if (themeWork && anim.Interval != 16) anim.Interval = 16;

        if (themeWork || chargeWork) Invalidate();
        else anim.Stop();   // 没事可做就停表，不空转
    }

    public void SetTheme(float target)
    {
        themeTarget = target;
        if (!Visible) { themeP = target; return; }   // 没显示时不做无意义的动画
        KickAnim();
    }

    public void ShowNearTray()
    {
        Rectangle wa = Screen.PrimaryScreen.WorkingArea;
        int x = wa.Right - W - 2;
        int y = wa.Bottom - H - 2;
        Location = new Point(x, y);
        themeP = app.ThemeP;
        themeTarget = app.ThemeP;
        Show();
        BringToFront();
        Activate();
        KickAnim();          // 打开面板才开始跑动画（充电时才有实际内容）
        Invalidate();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (NoAutoHide || dragging) return;
        // 刚显示时系统可能立刻给一次失活事件，留一段宽限期，避免面板一闪就没
        if ((DateTime.Now - shownAt).TotalMilliseconds < 450) return;
        Hide();
    }

    public bool NoAutoHide;

    protected override void OnShown(EventArgs e)
    {
        shownAt = DateTime.Now;
        base.OnShown(e);
    }

    // 关闭窗口只收起，真正退出走托盘右键菜单
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) { Hide(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging)
        {
            Point d = Control.MousePosition;
            Location = new Point(d.X - dragFrom.X, d.Y - dragFrom.Y);
            return;
        }
        bool hr = rcRefresh.Contains(e.Location);
        bool hc = rcCheck.Contains(e.Location);
        bool hs = rcSwitch.Contains(e.Location);
        bool hx = rcClose.Contains(e.Location);
        bool ht = rcStats.Contains(e.Location);
        bool overButton = hr || hc || hs || hx || ht;
        bool changed = hr != hoverRefresh || hc != hoverCheck || hs != hoverSwitch ||
                       hx != hoverClose || ht != hoverStats;
        hoverRefresh = hr; hoverCheck = hc; hoverSwitch = hs; hoverClose = hx; hoverStats = ht;
        // 光标只有「按在按钮上 = 手型」「正在拖动 = 四向箭头」，其余一律普通箭头。
        // 以前写的是 else if (e.Y < 44) Cursor = SizeAll，一旦划过顶部就再也不复位了。
        Cursor = overButton ? Cursors.Hand : (dragging ? Cursors.SizeAll : Cursors.Default);
        if (changed) Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;

        if (rcClose.Contains(e.Location)) { Hide(); return; }
        if (rcRefresh.Contains(e.Location)) { app.RequestRefresh(true); spinPhase = 0; spin.Start(); Invalidate(); return; }
        if (rcSwitch.Contains(e.Location))
        {
            // 交给面板自己做渐变，这里绝不能把 themeP 对齐到终点
            app.ToggleTheme();
            return;
        }
        if (rcCheck.Contains(e.Location))
        {
            app.SetAutoStart(!app.IsAutoStart());
            Invalidate();
            return;
        }
        if (rcStats.Contains(e.Location))
        {
            app.OpenStats();
            return;
        }
        if (e.Y < 44)
        {
            dragging = true;
            Cursor = Cursors.SizeAll;
            Point scr = Control.MousePosition;
            dragFrom = new Point(scr.X - Location.X, scr.Y - Location.Y);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        dragging = false;
        Cursor = Cursors.Default;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Theme t = Theme.Mix(Theme.Light(), Theme.DarkT(), themeP);
        Draw(e.Graphics, t);
    }

    public void Draw(Graphics g, Theme t)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        // 主体（窗口 Region 已是圆角，投影交给系统 CS_DROPSHADOW）
        using (SolidBrush bg = new SolidBrush(t.Bg)) g.FillPath(bg, bgPath);
        using (Pen pen = new Pen(t.Border, 1f)) g.DrawPath(pen, bgPath);
        g.SetClip(bgPath);

        int left = Pad + 16;
        int right = W - Pad - 16;
        int cx = (left + right) / 2;

        // ---- 标题 ----
        using (SolidBrush b = new SolidBrush(t.TextMain))
            g.DrawString("设备电量", FT10, b, left, 16);

        string sub;
        if (app.LastRead == DateTime.MinValue) sub = "正在读取…";
        else sub = "更新于 " + app.LastRead.ToString("HH:mm:ss");
        using (SolidBrush b = new SolidBrush(t.TextSub))
        {
            SizeF sz = g.MeasureString("设备电量", FT10);
            g.DrawString(sub, FT8, b, left + sz.Width + 10, 20);
        }

        // 关闭（只收起，不退出）—— 贴到卡片最右上角
        int btnY = 13, btnS = 26;
        int btnRight = W - Pad - 8;                 // 卡片右边缘再留 8px
        rcClose = new Rectangle(btnRight - btnS, btnY, btnS, btnS);
        using (SolidBrush cb = new SolidBrush(hoverClose ? t.Hover : Color.Transparent))
            g.FillEllipse(cb, rcClose);
        using (Pen xp = new Pen(hoverClose ? t.TextMain : t.TextSub, 1.6f))
        {
            xp.StartCap = LineCap.Round; xp.EndCap = LineCap.Round;
            g.DrawLine(xp, rcClose.X + 9, rcClose.Y + 9, rcClose.X + 17, rcClose.Y + 17);
            g.DrawLine(xp, rcClose.X + 17, rcClose.Y + 9, rcClose.X + 9, rcClose.Y + 17);
        }

        // 刷新按钮，紧挨着关闭按钮左边
        rcRefresh = new Rectangle(rcClose.X - btnS - 4, btnY, btnS, btnS);
        using (SolidBrush hb = new SolidBrush(hoverRefresh ? t.Hover : Color.Transparent))
            g.FillEllipse(hb, rcRefresh);
        using (Pen pp = new Pen(t.TextSub, 1.6f))
        {
            pp.StartCap = LineCap.Round; pp.EndCap = LineCap.Round;
            RectangleF ar = new RectangleF(rcRefresh.X + 7, rcRefresh.Y + 7, 12, 12);
            if (app.IsBusy)
            {
                // 正在读：画一段转动的弧，让「点了刷新」有明确反馈
                g.DrawArc(pp, ar, spinPhase, 260);
            }
            else
            {
                g.DrawArc(pp, ar, 40, 280);
                g.DrawLine(pp, rcRefresh.X + 16.5f, rcRefresh.Y + 5.5f, rcRefresh.X + 19.5f, rcRefresh.Y + 9.5f);
                g.DrawLine(pp, rcRefresh.X + 19.5f, rcRefresh.Y + 9.5f, rcRefresh.X + 14.5f, rcRefresh.Y + 10.5f);
            }
        }

        // 主题开关
        rcSwitch = new Rectangle(right - 40, H - Pad - 30, 40, 20);
        DrawSwitch(g, t, rcSwitch, themeP > 0.5f, hoverSwitch);

        // 统计按钮：紧挨在开关左边。做成细边框胶囊，和开关的「控件感」一致，
        // 又不抢开关（那是唯一的状态指示）的注意力。
        rcStats = new Rectangle(rcSwitch.X - 40 - 66, H - Pad - 31, 66, 22);
        using (GraphicsPath sp = IconCache.Round(rcStats, 11))
        {
            if (hoverStats)
                using (SolidBrush hb = new SolidBrush(t.Hover)) g.FillPath(hb, sp);
            using (Pen bp = new Pen(hoverStats ? t.TextSub : t.Border, 1f)) g.DrawPath(bp, sp);
        }
        {
            Color ic = hoverStats ? t.TextMain : t.TextSub;
            float baseline = rcStats.Y + 15.5f;
            using (Pen ip = new Pen(ic, 2.6f))
            {
                ip.StartCap = LineCap.Round; ip.EndCap = LineCap.Round;
                float x0 = rcStats.X + 12.5f;
                g.DrawLine(ip, x0, baseline, x0, baseline - 4);
                g.DrawLine(ip, x0 + 4.6f, baseline, x0 + 4.6f, baseline - 7.5f);
                g.DrawLine(ip, x0 + 9.2f, baseline, x0 + 9.2f, baseline - 11);
            }
            using (SolidBrush tb = new SolidBrush(ic))
                g.DrawString("统计", FT86, tb, rcStats.X + 25, rcStats.Y + 2);
        }

        // ---- 两张设备卡 ----
        Rectangle cardMs = new Rectangle(left, 46, right - left, 100);
        Rectangle cardKb = new Rectangle(left, 154, right - left, 100);
        DrawCard(g, t, cardMs, false);
        DrawCard(g, t, cardKb, true);

        // ---- 底部：开机自启 ----
        rcCheck = new Rectangle(left, H - Pad - 26, 132, 20);
        bool on = app.AutoStartChecked;
        int bs = 14;
        Rectangle box = new Rectangle(rcCheck.X, rcCheck.Y + 2, bs, bs);
        using (SolidBrush fb = new SolidBrush(on ? Color.FromArgb(62, 207, 142) : Color.Transparent))
        using (Pen bp2 = new Pen(on ? Color.FromArgb(62, 207, 142) : (hoverCheck ? t.TextSub : t.Border), 1.4f))
        using (GraphicsPath rp = IconCache.Round(box, 3.5f))
        {
            g.FillPath(fb, rp);
            g.DrawPath(bp2, rp);
        }
        if (on)
        {
            using (Pen ck = new Pen(Color.White, 1.8f))
            {
                ck.StartCap = LineCap.Round; ck.EndCap = LineCap.Round;
                g.DrawLine(ck, box.X + 3.4f, box.Y + 7.2f, box.X + 5.8f, box.Y + 9.8f);
                g.DrawLine(ck, box.X + 5.8f, box.Y + 9.8f, box.X + 10.4f, box.Y + 4.4f);
            }
        }
        using (SolidBrush lb = new SolidBrush(hoverCheck ? t.TextMain : t.TextSub))
            g.DrawString("开机自启动", FT86, lb, box.Right + 8, rcCheck.Y);

        // 主题标签
        using (SolidBrush lb = new SolidBrush(t.TextSub))
        {
            string txt = themeTarget > 0.5f ? "深色" : "浅色";
            SizeF sz = g.MeasureString(txt, FT86);
            g.DrawString(txt, FT86, lb, rcSwitch.X - sz.Width - 6, rcSwitch.Y + 3);
        }

        g.ResetClip();
    }

    void DrawSwitch(Graphics g, Theme t, Rectangle r, bool dark, bool hover)
    {
        using (GraphicsPath p = IconCache.Round(r, r.Height / 2f))
        {
            Color on = Color.FromArgb(76, 154, 255);
            Color off = hover ? Color.FromArgb(190, 198, 208) : Color.FromArgb(170, 178, 190);
            using (SolidBrush b = new SolidBrush(dark ? on : off)) g.FillPath(b, p);
        }
        int d = r.Height - 4;
        int x = dark ? r.Right - d - 2 : r.X + 2;
        using (SolidBrush kb = new SolidBrush(Color.White))
            g.FillEllipse(kb, x, r.Y + 2, d, d);
    }

    void DrawCard(Graphics g, Theme t, Rectangle card, bool isKb)
    {
        GraphicsPath cp = isKb ? cardKbPath : cardMsPath;
        using (SolidBrush cb = new SolidBrush(t.Card)) g.FillPath(cb, cp);
        using (Pen bp = new Pen(t.Border, 1f)) g.DrawPath(bp, cp);

        int lvl = isKb ? app.KbPercent : app.MsPercent;
        bool chg = isKb ? app.KbCharging : app.MsCharging;
        bool offline = isKb ? app.KbOffline : app.MsOffline;
        string name = isKb ? "键盘" : "鼠标";
        string tag = isKb ? "Veekos Shine60" : "Ninjutso Sora V3";
        // 断开时把环画成灰色空格，数字变 --，不再拿旧值冒充实时值
        int shown = offline ? -1 : lvl;
        Color col = Theme.Level(shown, chg);

        // 环形
        int cxx = card.X + 50, cyy = card.Y + 50, rad = 33, thick = 8;
        RectangleF arc = new RectangleF(cxx - rad, cyy - rad, rad * 2, rad * 2);
        using (Pen tp = new Pen(t.Track, thick))
        {
            tp.StartCap = LineCap.Round; tp.EndCap = LineCap.Round;
            g.DrawArc(tp, arc, 0, 360);
        }
        if (shown >= 0)
        {
            float sweep = 360f * (Math.Max(0, Math.Min(100, shown)) / 100f);
            if (sweep > 0.5f)
            {
                using (Pen gp = new Pen(Color.FromArgb(48, col), thick + 6))
                {
                    gp.StartCap = LineCap.Round; gp.EndCap = LineCap.Round;
                    g.DrawArc(gp, arc, -90, sweep);
                }
                using (Pen ap = new Pen(col, thick))
                {
                    ap.StartCap = LineCap.Round; ap.EndCap = LineCap.Round;
                    g.DrawArc(ap, arc, -90, sweep);
                }

                // 充电亮带：一段更亮的光沿已充段循环扫过。
                // 两头都是圆头（和电量弧同一线宽 → 圆角半径必然都是 4），
                // 前端最多走到「已充角度 - 圆头角度」，圆头正好收在电量弧的圆角内，
                // 绝不会探到灰色底环上；到末端时前端停住、尾端继续追，
                // 光带自然缩窄并淡出，而不是被切一刀。
                if (chg)
                {
                    float capDeg = (thick / 2f) / rad * 57.29578f;   // 圆头占掉的角度 ≈6.9°
                    float bandW = 26f;
                    float ph = anim.Enabled ? chargePhase : 0.42f;   // 截图模式给个静态落点
                    float pos = ph * (sweep + bandW);
                    float head = Math.Min(pos, Math.Max(sweep - capDeg, 0f));
                    float tail = Math.Max(Math.Min(pos - bandW, head), 0f);
                    float len = head - tail;
                    if (len > 0.4f)
                    {
                        int a = len < 12f ? (int)(30 + 170 * (len / 12f)) : 200;
                        using (Pen bp = new Pen(Color.FromArgb(a, 214, 235, 255), thick))
                        {
                            bp.StartCap = LineCap.Round; bp.EndCap = LineCap.Round;
                            g.DrawArc(bp, arc, -90 + tail, len);
                        }
                    }
                }
            }
        }

        // 中心数字
        string num = shown >= 0 ? shown.ToString() : "--";
        Font fNum = shown >= 100 ? FNum15 : FNum18;
        using (SolidBrush nb = new SolidBrush(shown >= 0 ? t.TextMain : t.TextSub))
        {
            SizeF sn = g.MeasureString(num, fNum);
            SizeF sp = g.MeasureString("%", FT75);
            float total = sn.Width + (shown >= 0 ? sp.Width * 0.75f : 0);
            float x0 = cxx - total / 2f;
            float y0 = cyy - sn.Height / 2f;
            g.DrawString(num, fNum, nb, x0, y0);
            if (shown >= 0)
            {
                using (SolidBrush pb = new SolidBrush(t.TextSub))
                    g.DrawString("%", FT75, pb, x0 + sn.Width - sp.Width * 0.25f, y0 + sn.Height - sp.Height - 4);
            }
        }

        // 右侧文字
        int tx = card.X + 100;
        using (SolidBrush nb = new SolidBrush(t.TextMain))
            g.DrawString(name, FT95, nb, tx, card.Y + 14);

        string status;
        Color scol;
        bool stale = app.Stale(isKb);
        string last = lvl >= 0 ? " · 上次 " + lvl + "%" : "";
        if (isKb)
        {
            if (!app.KbDriverUp) { status = "驱动未运行"; scol = Color.FromArgb(240, 81, 75); }
            else if (!app.KbDanglePresent) { status = "接收器已拔出"; scol = Color.FromArgb(240, 81, 75); }
            else if (app.KbOffline) { status = "已断开" + last; scol = Color.FromArgb(245, 165, 36); }
            else if (app.KbSleeping)
            {
                // 关机和休眠在数据上完全同形（实测：关机后驱动照样回 62%+false），
                // 所以不下结论，只说「未活跃」+ 这条读数有多旧 —— 可靠性交给用户判断。
                status = "未活跃 · 数据 " + TrayApp.Ago(app.KbLastOnline);
                scol = Color.FromArgb(122, 134, 152);
            }
            else if (lvl < 0) { status = "等待首次读数"; scol = t.TextSub; }
            else if (chg) { status = "充电中"; scol = Color.FromArgb(76, 154, 255); }
            else if (stale) { status = "无响应" + last; scol = Color.FromArgb(245, 165, 36); }
            else { status = "2.4G 已连接"; scol = t.TextSub; }
        }
        else
        {
            if (!app.MsPresent) { status = "接收器已拔出"; scol = Color.FromArgb(240, 81, 75); }
            else if (app.MsOffline) { status = "已断开" + last; scol = Color.FromArgb(245, 165, 36); }
            else if (app.MsIdle)
            {
                // 关机 / 深度休眠在数据上一样（接收器只回全零），不下结论，
                // 只如实说「未活跃」+ 这条读数有多旧 —— 可靠性交给你判断。
                status = "未活跃 · 数据 " + TrayApp.Ago(app.MsLastOk);
                scol = Color.FromArgb(122, 134, 152);
            }
            else if (lvl < 0) { status = "等待首次读数"; scol = t.TextSub; }
            else if (chg) { status = "充电中"; scol = Color.FromArgb(76, 154, 255); }
            else if (stale) { status = "无响应" + last; scol = Color.FromArgb(245, 165, 36); }
            else { status = "2.4G 已连接"; scol = t.TextSub; }
        }

        {
            using (SolidBrush db = new SolidBrush(scol))
                g.FillEllipse(db, tx + 1, card.Y + 36, 5, 5);
            using (SolidBrush sb = new SolidBrush(scol))
                g.DrawString(status, FT8, sb, tx + 10, card.Y + 31);

            // 型号只在真的放得下时才画，宁可少一行也不让文字爬出卡片
            string suffix = "· " + tag;
            float sx = tx + 14 + g.MeasureString(status, FT8).Width;
            if (sx + g.MeasureString(suffix, FT8).Width < card.Right - 10)
            {
                using (SolidBrush tb = new SolidBrush(t.TextSub))
                    g.DrawString(suffix, FT8, tb, sx, card.Y + 31);
            }
        }

        // 1 小时变化
        int delta = app.Delta1h(isKb);
        string dtxt;
        Color dcol;
        if (delta == int.MinValue) { dtxt = "—"; dcol = t.TextSub; }
        else if (delta > 0) { dtxt = "+" + delta + "%"; dcol = Color.FromArgb(62, 207, 142); }
        else if (delta < 0) { dtxt = delta + "%"; dcol = Color.FromArgb(245, 165, 36); }
        else { dtxt = "持平"; dcol = t.TextSub; }

        using (SolidBrush bb = new SolidBrush(dcol))
        {
            SizeF ds = g.MeasureString(dtxt, FT78);
            g.DrawString(dtxt, FT78, bb, card.Right - 14 - ds.Width, card.Y + 15);
        }

        // 趋势
        List<PointF> pts = app.Series(isKb);
        if (pts.Count >= 2)
        {
            float gx = tx;
            float gy = card.Y + 56;
            float gw = card.Right - 14 - gx;
            float gh = 26;

            float maxT = 1f;
            float minV = 100, maxV = 0;
            foreach (PointF p in pts)
            {
                if (p.X > maxT) maxT = p.X;
                if (p.Y < minV) minV = p.Y;
                if (p.Y > maxV) maxV = p.Y;
            }
            if (maxV - minV < 6) { minV -= 3; maxV += 3; }
            minV = Math.Max(0, minV - 2);
            maxV = Math.Min(100, maxV + 2);
            if (maxV - minV < 4) maxV = minV + 4;

            PointF[] sp = new PointF[pts.Count];
            for (int i = 0; i < pts.Count; i++)
            {
                float px = gx + gw * (pts[i].X / maxT);
                float py = gy + gh - gh * ((pts[i].Y - minV) / (maxV - minV));
                sp[i] = new PointF(px, py);
            }

            using (GraphicsPath lp = new GraphicsPath())
            {
                lp.AddCurve(sp, 0.4f);
                using (Pen ap = new Pen(Color.FromArgb(190, col), 1.6f))
                {
                    ap.StartCap = LineCap.Round; ap.EndCap = LineCap.Round;
                    g.DrawPath(ap, lp);
                }
                using (GraphicsPath fill = (GraphicsPath)lp.Clone())
                {
                    fill.AddLine(sp[sp.Length - 1].X, gy + gh, sp[0].X, gy + gh);
                    fill.CloseFigure();
                    using (LinearGradientBrush lg = new LinearGradientBrush(
                               new RectangleF(gx, gy, Math.Max(1, gw), gh + 1),
                               Color.FromArgb(70, col), Color.FromArgb(0, col), LinearGradientMode.Vertical))
                        g.FillPath(lg, fill);
                }
            }
            using (SolidBrush db = new SolidBrush(col))
            {
                float r2 = 2.2f;
                g.FillEllipse(db, sp[sp.Length - 1].X - r2, sp[sp.Length - 1].Y - r2, r2 * 2, r2 * 2);
            }
        }
        else
        {
            using (SolidBrush tb = new SolidBrush(t.TextSub))
            {
                string hint = isKb && !app.KbDriverUp ? "等待 Veekos 守护启动" : "正在积累趋势数据";
                g.DrawString(hint, FT76, tb, card.X + 100, card.Y + 62);
            }
        }
    }
}

// =====================================================================
//  历史统计窗口
//  面板底部「统计」按钮打开。左边贴着面板显示，Owner = 面板 ——
//  面板一收起它跟着收起，不会留一个孤零零的浮窗挂在桌面上。
//  数据全部来自 history.csv（每 4 分钟一个采样点，最多留 3 天）。
// =====================================================================
sealed class StatsPanel : Form
{
    public const int W = 520, H = 430;
    const int Pad = 8;

    readonly TrayApp app;
    readonly Timer fade;
    bool showKb;
    float themeP, themeTarget;

    Rectangle rcClose, rcMs, rcKb, plot, rcSlider, rcKnob, rcHelp, rcHelpAvg;
    bool hovClose, hovMs, hovKb, hovSlider, hovHelp, hovHelpAvg;
    bool dragging;
    Point dragFrom;

    // ---- 时间范围 ----
    // 键盘续航能到一个月，所以上限给到 120 天（= StatsStore 的保留期）。
    // 档位取整不取等比：6 小时看当天、1 天看一次充放、7 天看一周、30 天看一个月。
    static readonly double[] Ranges = new double[] { 6, 12, 24, 72, 168, 336, 720, 1440, 2880 };
    static readonly string[] RangeName = new string[]
        { "6 小时", "12 小时", "1 天", "3 天", "7 天", "14 天", "30 天", "60 天", "120 天" };
    const int TrackW = 108;
    int rangeIdx = 4;                 // 默认 7 天
    bool sliderDrag;
    double RangeHours { get { return Ranges[rangeIdx]; } }

    List<HistRow> rows = new List<HistRow>();
    List<Cycle> cycles = new List<Cycle>();
    // 画出来的点（屏幕坐标）+ 对应时刻/电量：悬停时按 X 找最近点
    List<PointF> drawn = new List<PointF>();
    List<DateTime> drawnAt = new List<DateTime>();
    List<int> drawnLvl = new List<int>();
    int hoverIdx = -1;

    Cycle lastDone;      // 最近一次完整循环（全量数据，不受时间窗影响）
    Cycle curCycle;      // 最后一次充满之后的本次使用（还没等到下一次充电）
    List<Cycle> allCycles = new List<Cycle>();   // 全量库里的所有循环，供「最近循环」列表用
    int avgCount;        // 全量库里有效完整循环的个数（≥0.25h）
    double avgHours;     // 这些循环折算到 0% 的平均时长；少于 2 次不算平均

    // 预计还能用多久：用放电片段的平均掉电速度折算
    bool predOk;
    double predRate, predHours, predObsH;
    string predVal = "--", predNote = "", predWhy = "";

    // 三个指标的排版。标签、数值、小字、问号的位置都在 LayoutHeader 里算，
    // 画和鼠标命中用同一份，省得两边对不上。
    const int MetricY = 288;
    int mLeft, mColW;

    static readonly GraphicsPath bgPath =
        IconCache.Round(new RectangleF(Pad, Pad, W - 2 * Pad, H - 2 * Pad), 14);

    static readonly Font S10 = new Font("Segoe UI", 10.5f, FontStyle.Bold);
    static readonly Font S95 = new Font("Segoe UI", 9.5f, FontStyle.Bold);
    static readonly Font SNum = new Font("Segoe UI", 12.5f, FontStyle.Bold);
    static readonly Font S8 = new Font("Segoe UI", 8f);
    static readonly Font S76 = new Font("Segoe UI", 7.6f);
    static readonly Font S70 = new Font("Segoe UI", 7f);

    static readonly Color Accent = Color.FromArgb(76, 154, 255);
    static readonly Color Good = Color.FromArgb(62, 207, 142);
    static readonly Color Warn = Color.FromArgb(245, 165, 36);

    public StatsPanel(TrayApp owner)
    {
        app = owner;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(32, 34, 38);
        ClientSize = new Size(W, H);
        themeP = app.ThemeP;
        themeTarget = app.ThemeP;
        ApplyRegion();

        fade = new Timer();
        fade.Interval = 16;
        fade.Tick += new EventHandler(OnFade);

        if (PreviewDays > 0) rangeIdx = NearestRange(PreviewDays * 24);
        else rangeIdx = DefaultRange();
        LayoutHeader();
        Reload();
    }

    // 打开时默认看多长：跟着库里实际存了多少数据走，但封顶 14 天。
    // 有 3 天就默认 3 天，有 7 天就默认 7 天 —— 不让用户一上来就面对半张空图；
    // 数据攒到 14 天以上也默认停在 14 天，30/60/120 天由用户自己拖滑块。
    int DefaultRange()
    {
        double span;
        if (Fake != null)
            span = Fake.Count > 1 ? (Fake[Fake.Count - 1].T - Fake[0].T).TotalHours : 0;
        else
            span = app.Stats.SpanHours(showKb ? "keyboard" : "mouse");

        if (span < Ranges[0]) return 0;        // 刚开始记录：先给最小档
        return Math.Min(NearestRange(span), 5);   // 5 = 14 天档
    }

    // 预览参数 --days=N 用：把天数换算成最接近的档位
    static int NearestRange(double hours)
    {
        int best = 0;
        double bd = double.MaxValue;
        for (int i = 0; i < Ranges.Length; i++)
        {
            double d = Math.Abs(Ranges[i] - hours);
            if (d < bd) { bd = d; best = i; }
        }
        return best;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ClassStyle |= 0x00020000;   // CS_DROPSHADOW
            return cp;
        }
    }

    void ApplyRegion()
    {
        Region old = Region;
        Region = new Region(bgPath);
        if (old != null) old.Dispose();
    }

    // 贴着面板左侧显示；屏幕放不下就退回左边距，不让它出屏
    public void ShowOwnedBy(Form owner)
    {
        if (owner != null) Owner = owner;
        Rectangle wa = Screen.PrimaryScreen.WorkingArea;
        int x = wa.Right - DetailPanel.W - W - 10;
        if (x < wa.Left + 8) x = wa.Left + 8;
        int y = wa.Bottom - H - 12;
        if (y < wa.Top + 8) y = wa.Top + 8;
        Location = new Point(x, y);
        themeP = app.ThemeP;
        themeTarget = app.ThemeP;
        Show();
        Activate();
    }

    public void SetTheme(float target)
    {
        themeTarget = target;
        if (!Visible) { themeP = target; return; }
        if (!fade.Enabled) fade.Start();
    }

    void OnFade(object s, EventArgs e)
    {
        float diff = themeTarget - themeP;
        if (Math.Abs(diff) < 0.006f) { themeP = themeTarget; fade.Stop(); }
        else themeP += diff * 0.22f;
        Invalidate();
    }

    int loadedRev = -2, loadedDev = -1;

    // 数据更新（12 秒一轮）时才重算，没打开就不做事。
    // 库里没有新行（电量没变、也没到心跳）就直接返回：原来每 12 秒都会
    // 把整个时间窗复制一遍、重跑循环识别和估算，纯属白烧 CPU。
    public void NotifyDataChanged()
    {
        if (!Visible) return;
        if (Fake == null && app.Stats.Rev == loadedRev && (showKb ? 1 : 0) == loadedDev) return;
        Reload();
        Invalidate();
    }

    // 预览 / 联动用：切换设备页
    public void SetDevice(bool kb)
    {
        showKb = kb;
        Reload();
        hoverIdx = -1;
        Invalidate();
    }

    void Reload()
    {
        string dev = showKb ? "keyboard" : "mouse";
        List<HistRow> all;
        if (Fake != null)
        {
            DateTime fcut = DateTime.Now.AddHours(-RangeHours);
            rows = new List<HistRow>();
            for (int i = 0; i < Fake.Count; i++) if (Fake[i].T >= fcut) rows.Add(Fake[i]);
            loadedRev = -2;
            all = new List<HistRow>(Fake);
        }
        else
        {
            // 统计窗打开时自动读长期库（内存里已经是 stats.csv 的内容），不用手动导入
            loadedRev = app.Stats.Rev;
            loadedDev = showKb ? 1 : 0;
            rows = app.Stats.Copy(dev, RangeHours);
            // 续航指标和「最近循环」属于长期记录，不能跟着曲线时间窗一起滑走：
            // 取全量库（保留 120 天）另算一遍。曲线和估算仍用窗内 rows。
            all = app.Stats.Copy(dev, StatsStore.Days * 24 + 24);
        }
        // 先滤掉 ±1~2 的读数毛刺，再找充电段：键盘的单个突起不该被当成一次充电
        rows = Cycle.Denoise(rows);
        cycles = Cycle.Detect(rows);

        all = Cycle.Denoise(all);
        allCycles = Cycle.Detect(all);

        lastDone = null;
        curCycle = null;
        double sumAvg = 0; avgCount = 0;
        for (int i = 0; i < allCycles.Count; i++)
        {
            Cycle c = allCycles[i];
            if (!c.Complete) { curCycle = c; continue; }
            if (c.Use.TotalHours < 0.25) continue;   // 拔插几分钟就完工的不算一次续航
            lastDone = c;
            sumAvg += c.EstHours;
            avgCount++;
        }
        avgHours = avgCount > 0 ? sumAvg / avgCount : 0;

        CalcPredict();
    }

    // ---- 预计还能用多久 ----
    // 平均耗电 = 放电时段累计掉电 ÷ 有效时长；预计天数再按剩余电量折算。
    // 数据不够就明确说「不够」，绝不用一两个采样点硬猜一个数出来。
    void CalcPredict()
    {
        predOk = false; predRate = 0; predHours = 0; predObsH = 0;
        predVal = "--"; predNote = ""; predWhy = "";

        int lvl = showKb ? app.KbPercent : app.MsPercent;
        bool chg = showKb ? app.KbCharging : app.MsCharging;

        if (lvl < 0) { predWhy = "现在读不到电量"; return; }
        if (chg) { predWhy = "充电中，充满再估"; return; }

        double obsH, dropTot;
        int drops;
        if (!DischargeRate(rows, out predRate, out obsH, out dropTot, out drops))
        {
            // 差哪一条就说哪一条，别丢一句没用的「数据不足」了事
            if (rows.Count < 6) predWhy = "记录太少，暂不估算";
            else if (obsH < MinObsHours) predWhy = "有效记录不足 8 小时";
            else if (dropTot < MinDropPct) predWhy = "累计掉电不足 4%";
            else predWhy = "读数变化太少，暂不估算";
            return;
        }

        // 以前留 5% 余量并把负数压 0：电量掉到 5% 以下以后预测恒为 0，界面一直卡在
        // 「不到 1 小时」。实测 5%→4% 还能撑两小时，5% 余量并不成立，现在算到 0%。
        double h = lvl / predRate;
        if (h < 0) h = 0;

        predOk = true;
        predHours = h;
        predObsH = obsH;
        predVal = lvl <= 0 ? "电量耗尽" : Rem(h);
        // 小字只留速率。「实测 xx 小时」是过程量，写多了反而挤掉有用的信息。
        predNote = predRate.ToString("0.00") + "%/时";
    }

    // 从采样里量出「每小时掉几个点」。三条硬规则保证结果不飘：
    //  1) 充电段（电量在涨的那几行）整段跳过，那不是耗电；
    //  2) 两次读数间隔超过 8 小时的一律跳过 —— 那种空档只可能是程序没在跑，
    //     设备多半也一起关了，把这段算进「使用时长」会把续航估成天文数字；
    //  3) 电量没变的间隔照样计入时长（设备在待机也在耗电），否则高频使用者会被高估。
    // 返回值 false = 数据量不够，调用方显示 --。
    const double MaxGapHours = Cycle.MaxGapHours, MinObsHours = 8, MinDropPct = 4;
    const int MinDrops = 3;

    bool DischargeRate(List<HistRow> rs, out double rate, out double obsH, out double dropTot, out int drops)
    {
        rate = 0; obsH = 0; dropTot = 0; drops = 0;
        int n = rs == null ? 0 : rs.Count;
        if (n < 6) return false;

        bool[] chg = new bool[n];
        for (int k = 0; k < cycles.Count; k++)
        {
            Cycle c = cycles[k];
            if (c.StartIdx < 0 || c.FullIdx < c.StartIdx) continue;
            // StartIdx 是上升前的基准行，本身还在放电，不算充电
            for (int j = c.StartIdx + 1; j <= c.FullIdx && j < n; j++) chg[j] = true;
        }

        // 不能把每个「跌 1%」的相邻区间加起来：键盘读数 ±1~2 的来回会让波动单向累积
        // （14 天净掉 11% 被加出 35%）。也不能所有点放一条直线拟合：充满会把电量
        // 抬回 100%，跨充电段拟合斜率直接反号。
        // 做法：被充电段或 >8h 空档切开的每一段在线连续放电，各自做「电量 vs 在线
        // 时长」最小二乘拟合，再把各段按小时数汇总。段内噪声在斜率里互相抵消。
        List<double> tx = new List<double>(), ty = new List<double>();
        for (int i = 0; i + 1 < n; i++)
        {
            // 只跳过「终点落在充电段里」的区间：上升段以及段内都算充电。
            // 原来 chg[i] || chg[i+1] 会把「充满那一行 → 下一行」这个合法放电区间
            // 也一起丢掉，等于每次充满少算 1~2% 的观测，估计会略微偏慢。
            if (chg[i + 1]) { AccumRun(tx, ty, ref obsH, ref dropTot); continue; }
            double gap = (rs[i + 1].T - rs[i].T).TotalHours;
            if (gap <= 0 || gap > MaxGapHours) { AccumRun(tx, ty, ref obsH, ref dropTot); continue; }
            if (tx.Count == 0) { tx.Add(0); ty.Add(rs[i].Lvl); }
            tx.Add(tx[tx.Count - 1] + gap);
            ty.Add(rs[i + 1].Lvl);
            if (rs[i].Lvl > rs[i + 1].Lvl) drops++;
        }
        AccumRun(tx, ty, ref obsH, ref dropTot);

        if (obsH < MinObsHours || dropTot < MinDropPct || drops < MinDrops) return false;
        rate = dropTot / obsH;
        return rate > 0;
    }

    // 收尾一段连续放电：对 (在线时长, 电量) 点列做最小二乘，掉电 = -斜率 × 时长
    static void AccumRun(List<double> tx, List<double> ty, ref double obsH, ref double dropTot)
    {
        int m = tx.Count;
        double H = m > 0 ? tx[m - 1] : 0;
        if (m >= 2 && H > 0)
        {
            double sx = 0, sy = 0, sxy = 0, sxx = 0;
            for (int i = 0; i < m; i++)
            {
                sx += tx[i]; sy += ty[i];
                sxy += tx[i] * ty[i]; sxx += tx[i] * tx[i];
            }
            double den = m * sxx - sx * sx;
            if (den > 1e-9)
            {
                double slope = (m * sxy - sx * sy) / den;   // 负 = 电量在掉
                dropTot += -slope * H;
                obsH += H;
            }
        }
        tx.Clear(); ty.Clear();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) { Close(); return true; }
        // ←/→ 也能调时间范围：拖拽条不好点的时候用键盘更省事
        if (keyData == Keys.Left) { SetRange(rangeIdx - 1); return true; }
        if (keyData == Keys.Right) { SetRange(rangeIdx + 1); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging)
        {
            Point d = Control.MousePosition;
            Location = new Point(d.X - dragFrom.X, d.Y - dragFrom.Y);
            return;
        }
        if (sliderDrag)
        {
            // 拖动中不做悬停计算：每移动一像素就重算一次曲线，纯属浪费
            SetRangeFromX(e.X);
            return;
        }

        bool hc = rcClose.Contains(e.Location);
        bool hm = rcMs.Contains(e.Location);
        bool hk = rcKb.Contains(e.Location);
        bool hsl = rcSlider.Contains(e.Location);
        bool hh = rcHelp.Contains(e.Location);
        bool ha = rcHelpAvg.Contains(e.Location);
        bool changed = hc != hovClose || hm != hovMs || hk != hovKb || hsl != hovSlider
                    || hh != hovHelp || ha != hovHelpAvg;
        hovClose = hc; hovMs = hm; hovKb = hk; hovSlider = hsl; hovHelp = hh; hovHelpAvg = ha;

        int idx = -1;
        if (plot.Contains(e.Location) && drawn.Count > 0)
        {
            float best = float.MaxValue;
            for (int i = 0; i < drawn.Count; i++)
            {
                float d = Math.Abs(drawn[i].X - e.X);
                if (d < best) { best = d; idx = i; }
            }
        }
        if (idx != hoverIdx) { hoverIdx = idx; changed = true; }

        Cursor = (hc || hm || hk || hsl || hh || ha) ? Cursors.Hand : Cursors.Default;
        if (changed) Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        if (rcClose.Contains(e.Location)) { Close(); return; }
        if (rcSlider.Contains(e.Location))
        {
            sliderDrag = true;
            Cursor = Cursors.Hand;
            SetRangeFromX(e.X);
            Invalidate();
            return;
        }
        if (rcMs.Contains(e.Location)) { if (showKb) { showKb = false; Reload(); hoverIdx = -1; Invalidate(); } return; }
        if (rcKb.Contains(e.Location)) { if (!showKb) { showKb = true; Reload(); hoverIdx = -1; Invalidate(); } return; }
        if (e.Y < 52)
        {
            dragging = true;
            Cursor = Cursors.SizeAll;
            Point scr = Control.MousePosition;
            dragFrom = new Point(scr.X - Location.X, scr.Y - Location.Y);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        dragging = false;
        sliderDrag = false;
        Cursor = Cursors.Default;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Draw(e.Graphics, Theme.Mix(Theme.Light(), Theme.DarkT(), themeP));
    }

    public void Draw(Graphics g, Theme t)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        using (SolidBrush bg = new SolidBrush(t.Bg)) g.FillPath(bg, bgPath);
        using (Pen pen = new Pen(t.Border, 1f)) g.DrawPath(pen, bgPath);
        g.SetClip(bgPath);

        int left = Pad + 16;
        int right = W - Pad - 16;

        // ---- 标题 ----
        using (SolidBrush b = new SolidBrush(t.TextMain))
            g.DrawString("电量统计", S10, b, left, 14);

        // 关闭
        LayoutHeader();
        using (SolidBrush cb = new SolidBrush(hovClose ? t.Hover : Color.Transparent))
            g.FillEllipse(cb, rcClose);
        using (Pen xp = new Pen(hovClose ? t.TextMain : t.TextSub, 1.6f))
        {
            xp.StartCap = LineCap.Round; xp.EndCap = LineCap.Round;
            g.DrawLine(xp, rcClose.X + 9, rcClose.Y + 9, rcClose.X + 17, rcClose.Y + 17);
            g.DrawLine(xp, rcClose.X + 17, rcClose.Y + 9, rcClose.X + 9, rcClose.Y + 17);
        }

        // 时间范围拖拽条（关闭按钮左边）
        DrawRange(g, t);

        string tag = showKb ? "Veekos Shine60" : "Ninjutso Sora V3";
        int cur = showKb ? app.KbPercent : app.MsPercent;
        string sub = tag + " · 当前 " + (cur >= 0 ? cur + "%" : "--") + " · 保存 " + StatsStore.Days + " 天";
        using (SolidBrush b = new SolidBrush(t.TextSub))
            g.DrawString(sub, S76, b, left, 41);

        // ---- 设备切换（分段控件） ----
        int tw = 68, th = 25;
        Rectangle seg = new Rectangle(left, 60, tw * 2 + 4, th);
        using (GraphicsPath sp = IconCache.Round(seg, th / 2f))
        using (SolidBrush sb = new SolidBrush(t.Track)) g.FillPath(sb, sp);
        rcMs = new Rectangle(seg.X + 2, seg.Y + 2, tw, th - 4);
        rcKb = new Rectangle(rcMs.Right + 2, seg.Y + 2, tw, th - 4);
        DrawSeg(g, t, rcMs, "鼠标", !showKb, hovMs);
        DrawSeg(g, t, rcKb, "键盘", showKb, hovKb);

        // ---- 曲线 ----
        plot = new Rectangle(left + 30, 96, right - left - 30, 166);
        DrawChart(g, t);

        // ---- 三个指标：上次续航 / 本次已用 / 预计剩余可用 ----
        // 每栏固定只放自己的数，「上次续航」不再借位显示「已用 xx 小时」。
        int my = MetricY;
        string v1 = "--", n1 = "还没有完整循环";
        if (lastDone != null)
        {
            // 续航统一折算到 0%：用到 7% 就充电的轮次也能和用到 2% 的轮次直接比
            v1 = lastDone.Extrapolated ? "约 " + Dur2(lastDone.EstHours) : Dur(lastDone.Use);
            n1 = lastDone.Peak + "% → " + lastDone.Low + "%";
            if (lastDone.Extrapolated)
                n1 += " · 实测 " + Dur2(lastDone.UseHours);
        }
        DrawMetric(g, t, mLeft, my, "上次续航", v1, n1);

        bool charging = showKb ? app.KbCharging : app.MsCharging;
        string v2 = "--", n2;
        if (curCycle != null && !charging)
        {
            v2 = Dur(curCycle.Use);
            n2 = "充满 " + curCycle.Peak + "% 之后";
        }
        else if (charging) n2 = "充电中，充满后重新计时";
        else n2 = "还没有充满记录";
        DrawMetric(g, t, mLeft + mColW, my, "本次已用", v2, n2);

        // 第三列：预计还能撑多久。数据不够时只显示 -- 和原因，不给假数字。
        DrawMetric(g, t, mLeft + mColW * 2, my, "预计剩余可用", predVal,
            predOk ? predNote : predWhy);
        DrawQIcon(g, t, rcHelpAvg, hovHelpAvg || ShowAvgHelp);
        DrawQIcon(g, t, rcHelp, hovHelp || ShowHelp);
        if (hovHelpAvg || ShowAvgHelp)
            DrawTip(g, t, rcHelpAvg, "历史平均续航 · 怎么算的", AvgTipLines());
        if (hovHelp || ShowHelp)
            DrawTip(g, t, rcHelp, "预计剩余可用 · 怎么算的", HelpLines);

        // ---- 分隔 ----
        using (Pen lp = new Pen(t.Border, 1f))
            g.DrawLine(lp, left, 344, right, 344);

        // ---- 最近几次循环（全量库，不受上面时间窗影响）----
        using (SolidBrush b = new SolidBrush(t.TextSub))
            g.DrawString("最近循环", S76, b, left, 352);

        int shown = 0;
        for (int i = allCycles.Count - 1; i >= 0 && shown < 3; i--)
        {
            Cycle c = allCycles[i];
            if (!c.Complete) continue;
            double h = c.Use.TotalHours;
            if (h < 0.25) continue;

            int y = 366 + shown * 18;
            using (SolidBrush tb = new SolidBrush(t.TextMain))
                g.DrawString(c.Full.ToString("M-d HH:mm") + " → " + c.Next.ToString("M-d HH:mm"), S8, tb, left, y);

            using (SolidBrush tb = new SolidBrush(t.TextSub))
                g.DrawString(c.Peak + "% → " + c.Low + "%", S8, tb, left + 236, y);

            string ds = c.Extrapolated ? "约 " + Dur2(c.EstHours) : Dur(c.Use);
            using (SolidBrush db = new SolidBrush(t.TextMain))
            {
                SizeF sz = g.MeasureString(ds, S8);
                g.DrawString(ds, S8, db, right - sz.Width, y);
            }
            shown++;
        }

        if (shown == 0)
        {
            using (SolidBrush b = new SolidBrush(t.TextSub))
                g.DrawString("还没有完整循环。攒够一次「充满 → 用掉 → 再充电」，这里就会出现续航记录。",
                    S76, b, left, 368);
        }

        g.ResetClip();
    }

    // 关闭按钮、拖拽条、三个指标的位置。画和点都用这一份，避免两边对不上。
    void LayoutHeader()
    {
        int right = W - Pad - 16;
        rcClose = new Rectangle(right - 26, 13, 26, 26);
        rcSlider = new Rectangle(rcClose.X - 14 - TrackW, 12, TrackW, 28);

        mLeft = Pad + 16;
        mColW = (right - mLeft) / 3;
        // 两个问号都跟在标签后面：7.6pt 下四个汉字墨迹约 44px，标签起点到
        // 圆心留 52px（视觉缝约 8px）；「预计剩余可用」六个汉字多 21px → 73。
        // 圆心要压在汉字的视觉中线上（墨迹 290~299，中心 294.5），所以
        // 13px 的圆从 288 开始，不是从 289 —— 差这一像素肉眼就能看出来。
        rcHelpAvg = new Rectangle(mLeft + 52, MetricY, 13, 13);
        rcHelp = new Rectangle(mLeft + mColW * 2 + 73, MetricY, 13, 13);
    }

    // 时间范围拖拽条：一条细轨道 + 一个圆滑块，吸附到 9 个档位。
    // 放右上角是因为它控制的是「整张图看多长」，属于全局视角，不是某个图例。
    void DrawRange(Graphics g, Theme t)
    {
        int cy = rcSlider.Y + rcSlider.Height / 2;
        int x0 = rcSlider.X + 5, x1 = rcSlider.Right - 5;
        float kx = x0 + (x1 - x0) * (rangeIdx / (float)(Ranges.Length - 1));
        rcKnob = new Rectangle((int)(kx - 7), cy - 7, 14, 14);

        using (GraphicsPath tp = IconCache.Round(new RectangleF(rcSlider.X, cy - 2f, TrackW, 4f), 2f))
        using (SolidBrush tb = new SolidBrush(t.Track)) g.FillPath(tb, tp);

        if (kx > rcSlider.X + 3f)
            using (GraphicsPath fp = IconCache.Round(new RectangleF(rcSlider.X, cy - 2f, kx - rcSlider.X + 1f, 4f), 2f))
            using (SolidBrush fb = new SolidBrush(Accent)) g.FillPath(fb, fp);

        // 右端点一个小点：暗示「还能往右拉」，不然看起来像到头了
        using (SolidBrush db = new SolidBrush(Color.FromArgb(t.Dark ? 96 : 80, t.TextSub)))
            g.FillEllipse(db, x1 - 1.4f, cy - 1.4f, 2.8f, 2.8f);

        // 滑块：先铺一圈底色当「白边」，深浅主题都不会糊进轨道
        float rad = (hovSlider || sliderDrag) ? 5.6f : 4.8f;
        using (SolidBrush kb = new SolidBrush(t.Bg))
            g.FillEllipse(kb, kx - rad - 1.8f, cy - rad - 1.8f, (rad + 1.8f) * 2, (rad + 1.8f) * 2);
        using (SolidBrush ab = new SolidBrush(Accent))
            g.FillEllipse(ab, kx - rad, cy - rad, rad * 2, rad * 2);

        // 当前范围，右对齐贴轨道左端
        using (SolidBrush lb = new SolidBrush(hovSlider || sliderDrag ? t.TextMain : t.TextSub))
        using (StringFormat sf = new StringFormat())
        {
            sf.Alignment = StringAlignment.Far;
            sf.LineAlignment = StringAlignment.Center;
            g.DrawString("近 " + RangeName[rangeIdx], S70, lb,
                new RectangleF(rcSlider.X - 96, rcSlider.Y, 90, rcSlider.Height), sf);
        }
    }

    void SetRange(int idx)
    {
        if (idx < 0) idx = 0;
        if (idx >= Ranges.Length) idx = Ranges.Length - 1;
        if (idx == rangeIdx) return;
        rangeIdx = idx;
        Reload();
        hoverIdx = -1;
        Invalidate();
    }

    void SetRangeFromX(int x)
    {
        float f = (x - (rcSlider.X + 5)) / (float)(TrackW - 10);
        if (f < 0f) f = 0f;
        if (f > 1f) f = 1f;
        SetRange((int)Math.Round(f * (Ranges.Length - 1)));
    }

    void DrawSeg(Graphics g, Theme t, Rectangle r, string txt, bool on, bool hov)
    {
        if (on)
        {
            // 选中项用卡片色浮起来，和右侧的开关、面板卡片是同一层语义
            using (GraphicsPath p = IconCache.Round(r, r.Height / 2f))
            using (SolidBrush b = new SolidBrush(t.Card)) g.FillPath(b, p);
            using (GraphicsPath p2 = IconCache.Round(r, r.Height / 2f))
            using (Pen bp = new Pen(t.Border, 1f)) g.DrawPath(bp, p2);
        }
        else if (hov)
        {
            using (GraphicsPath p = IconCache.Round(r, r.Height / 2f))
            using (SolidBrush b = new SolidBrush(Color.FromArgb(28, t.TextMain))) g.FillPath(b, p);
        }
        using (SolidBrush tb = new SolidBrush(on ? t.TextMain : t.TextSub))
        {
            SizeF sz = g.MeasureString(txt, S8);
            g.DrawString(txt, S8, tb, r.X + (r.Width - sz.Width) / 2f, r.Y + (r.Height - sz.Height) / 2f);
        }
    }

    void DrawMetric(Graphics g, Theme t, int x, int y, string label, string value, string note)
    {
        using (SolidBrush lb = new SolidBrush(t.TextSub)) g.DrawString(label, S76, lb, x, y);
        using (SolidBrush vb = new SolidBrush(t.TextMain)) g.DrawString(value, SNum, vb, x, y + 12);
        using (SolidBrush nb = new SolidBrush(t.TextSub)) g.DrawString(note, S70, nb, x, y + 32);
    }

    // 「预计剩余可用」旁边的小问号。悬停时在指标上方展开说明卡 ——
    // 往上放而不是往下，否则会正好盖住用户正在指的这三个数。
    static readonly string[] HelpLines = new string[]
    {
        "· 掉电速度 = 掉电% ÷ 在线时长，充电不算",
        "· 还能用 = 当前电量 ÷ 掉电速度（算到 0%）",
        "· 数据不够就显示 --",
    };

    // 圆里的问号。不用字体、不用位图，全部按圆心算坐标 ——
    // 字体方案（渲到小位图再按包围盒贴）受整数取整和抗锯齿淡边影响，
    // 反复微调总是差 1~2px；13px 的圆上这点偏斜非常显眼。矢量没有取整误差。
    static void DrawQMark(Graphics g, Color c, Rectangle rc)
    {
        float cx = rc.X + rc.Width / 2f, cy = rc.Y + rc.Height / 2f;
        float r = 2.4f, ay = cy - 1.22f;        // 钩子弧心在整体上方一点
        using (Pen p = new Pen(c, 1.15f))
        {
            p.StartCap = LineCap.Round;
            p.EndCap = LineCap.Round;
            p.LineJoin = LineJoin.Round;
            using (GraphicsPath path = new GraphicsPath())
            {
                // 从左侧偏下起笔，顺时针绕过头顶到右侧，再斜着收到中线上
                path.AddArc(cx - r, ay - r, r * 2, r * 2, 160f, 220f);
                float ex = cx + r * (float)Math.Cos(20 * Math.PI / 180);
                float ey = ay + r * (float)Math.Sin(20 * Math.PI / 180);
                path.AddLine(ex, ey, cx, cy + 1.3f);
                g.DrawPath(p, path);
            }
            g.DrawLine(p, cx, cy + 1.25f, cx, cy + 2.35f);
        }
        using (SolidBrush b = new SolidBrush(c))
            g.FillEllipse(b, cx - 0.65f, cy + 2.35f, 1.3f, 1.3f);
    }

    // 指标标签旁边的小问号（悬停出说明卡）。圆 + 矢量问号。
    void DrawQIcon(Graphics g, Theme t, Rectangle rc, bool on)
    {
        Color c = on ? t.TextMain : t.TextSub;
        using (Pen p = new Pen(c, 1.15f))
            g.DrawEllipse(p, rc.X + 0.6f, rc.Y + 0.6f, rc.Width - 1.2f, rc.Height - 1.2f);

        // 问号用矢量画：字体排版出来的「?」墨迹天生偏左上，7pt 在 13px 圆里
        // 还会糊成一团。圆弧 + 斜尾 + 圆点，位置全是算出来的，绝对居中。
        DrawQMark(g, c, rc);
    }

    // 「历史平均续航」说明卡的文字。数据不足就直说，不硬凑平均。
    string[] AvgTipLines()
    {
        if (avgCount >= 2)
            return new string[]
            {
                "· 每轮「充满 → 下次充电」折算到 0% 的时长",
                "· 剩余电量按该轮掉电速度估算，至少 2 轮",
                "· 现在 " + avgCount + " 轮，平均 " + Dur2(avgHours),
            };
        return new string[]
        {
            "· 每轮「充满 → 下次充电」折算到 0% 的时长",
            "· 剩余电量按该轮掉电速度估算，至少 2 轮",
            "· 数据不足（现在 " + avgCount + " 轮）",
        };
    }

    // 悬停/预览的说明卡：在指标行上方展开，底部小尖指向触发它的问号。
    // 往上放而不是往下，否则会正好盖住用户正在指的这三个数。
    void DrawTip(Graphics g, Theme t, Rectangle anchor, string title, string[] lines)
    {
        int cw = 292, lh = 16, pad = 12;
        int ch = pad * 2 + 17 + lh * lines.Length;
        int tipX = anchor.X + anchor.Width / 2;
        int cx = tipX - cw / 2;
        if (cx < Pad + 4) cx = Pad + 4;
        if (cx + cw > W - Pad - 4) cx = W - Pad - 4 - cw;
        int cyy = MetricY - 6 - ch;      // 底边贴着指标行上方
        if (cyy < 20) cyy = 20;

        using (SolidBrush sb = new SolidBrush(t.Shadow))
            g.FillPath(sb, IconCache.Round(new RectangleF(cx + 2, cyy + 3, cw, ch), 10));

        using (GraphicsPath p = IconCache.Round(new RectangleF(cx, cyy, cw, ch), 10))
        {
            using (SolidBrush b = new SolidBrush(t.Card)) g.FillPath(b, p);
            using (Pen bp = new Pen(t.Border, 1f)) g.DrawPath(bp, p);
        }
        // 底部小尖指回问号，让人知道这张卡是它弹出来的
        PointF[] tri = new PointF[]
        {
            new PointF(tipX - 6, cyy + ch - 1f), new PointF(tipX + 6, cyy + ch - 1f),
            new PointF(tipX, cyy + ch + 6f)
        };
        using (SolidBrush b = new SolidBrush(t.Card)) g.FillPolygon(b, tri);
        using (Pen bp = new Pen(t.Border, 1f))
        {
            g.DrawLine(bp, tri[0], tri[2]);
            g.DrawLine(bp, tri[2], tri[1]);
        }

        using (SolidBrush hb = new SolidBrush(t.TextMain))
            g.DrawString(title, S76, hb, cx + pad, cyy + pad);
        using (SolidBrush lb = new SolidBrush(t.TextSub))
            for (int i = 0; i < lines.Length; i++)
                g.DrawString(lines[i], S70, lb, cx + pad, cyy + pad + 17 + i * lh);
    }

    void DrawChart(Graphics g, Theme t)
    {
        Rectangle r = plot;
        drawn.Clear(); drawnAt.Clear(); drawnLvl.Clear();
        int cur = showKb ? app.KbPercent : app.MsPercent;

        // 纵向范围：固定 0~100 在电量低的时候整条线会贴着底边，什么都看不出来。
        // 按数据自适应，但刻度落在整数档上（5/10/20/25/50），不会出现 11、37 这种刻度。
        yLo = 0; yHi = 100; int yStep = 25;
        if (rows.Count >= 3)
        {
            int mn = 100, mx = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].Lvl < mn) mn = rows[i].Lvl;
                if (rows[i].Lvl > mx) mx = rows[i].Lvl;
            }
            mn = Math.Max(0, mn - 3);
            mx = Math.Min(100, mx + 3);
            int[] steps = new int[] { 5, 10, 20, 25, 50 };
            yStep = 25;
            for (int i = 0; i < steps.Length; i++)
            {
                if ((mx - mn) / (double)steps[i] <= 5) { yStep = steps[i]; break; }
            }
            yLo = (mn / yStep) * yStep;
            yHi = ((mx + yStep - 1) / yStep) * yStep;
            if (yHi <= yLo) yHi = Math.Min(100, yLo + yStep);
        }

        // 横向网格 + 电量刻度
        using (Pen gp = new Pen(Color.FromArgb(t.Dark ? 34 : 26, t.Border), 1f))
            for (int v = yLo; v <= yHi; v += yStep)
                g.DrawLine(gp, r.Left, Y(r, v), r.Right, Y(r, v));

        using (StringFormat sf = new StringFormat())
        {
            sf.Alignment = StringAlignment.Far;
            sf.LineAlignment = StringAlignment.Center;
            using (SolidBrush tb = new SolidBrush(t.TextSub))
                for (int v = yLo; v <= yHi; v += yStep)
                    g.DrawString(v.ToString(), S70, tb,
                        new RectangleF(r.Left - 32, Y(r, v) - 7, 24, 14), sf);
        }

        // 横轴固定成「现在往前推 RangeHours」，不再拿第一条采样当起点 ——
        // 否则抽稀 / 只记变化点之后，第一条可能离左边界很远，整条曲线挤在右边。
        DateTime t1 = DateTime.Now;
        DateTime t0 = t1.AddHours(-RangeHours);
        double span = Math.Max(60, RangeHours * 3600);

        if (rows.Count < 3)
        {
            Center(g, RangeName[rangeIdx] + "内没有采样", t.TextMain, S95, r, -8);
            Center(g, "把右上角的拖拽条往右拉，或者等程序多记录一会儿", t.TextSub, S76, r, 10);
            return;
        }

        // 采样点太多就抽稀：曲线只要形状，鼠标悬停照样能定位到最近的点
        int step = rows.Count > 520 ? (rows.Count + 519) / 520 : 1;
        for (int i = 0; i < rows.Count; i += step) AddPoint(r, rows[i], t0, span);
        HistRow last = rows[rows.Count - 1];
        if (drawn.Count == 0 || drawnAt[drawn.Count - 1] != last.T) AddPoint(r, last, t0, span);
        if (drawn.Count < 2) return;

        PointF[] pts = drawn.ToArray();
        using (GraphicsPath lp = new GraphicsPath())
        {
            lp.AddLines(pts);
            Color lineCol = Good;
            if (cur >= 0 && cur <= 15) lineCol = Color.FromArgb(240, 81, 75);
            else if (cur >= 0 && cur <= 35) lineCol = Warn;

            using (GraphicsPath fill = (GraphicsPath)lp.Clone())
            {
                fill.AddLine(pts[pts.Length - 1].X, r.Bottom, pts[0].X, r.Bottom);
                fill.CloseFigure();
                using (LinearGradientBrush lg = new LinearGradientBrush(
                           new RectangleF(r.Left, r.Top, Math.Max(1, r.Width), r.Height),
                           Color.FromArgb(58, lineCol), Color.FromArgb(0, lineCol), LinearGradientMode.Vertical))
                    g.FillPath(lg, fill);
            }
            using (Pen ap = new Pen(Color.FromArgb(215, lineCol), 1.7f))
            {
                ap.StartCap = LineCap.Round; ap.EndCap = LineCap.Round;
                ap.LineJoin = LineJoin.Round;
                g.DrawPath(ap, lp);
            }
        }

        // 充电区间用充电蓝再描一遍：跟托盘图标充电时的旋转圈同一个蓝。
        // 主线是按「当前电量」着色的（红/黄/绿），充电段混在里面看不出来，
        // 单独描一层就不用去数刻度判断哪段在充。
        DrawChargeSpans(g, t0, span, r);

        // 每次充满的位置：一条淡淡的竖线 + 一个蓝点，一眼能看出循环边界。
        // 范围拉到一个月时会有几十次循环，虚线会变成一片栅栏 —— 那种情况只留点。
        int vis = 0;
        for (int i = 0; i < cycles.Count; i++)
            if (cycles[i].Full >= t0 && cycles[i].Full <= t1) vis++;
        bool dashes = vis <= 30;

        using (Pen mp = new Pen(Color.FromArgb(64, Accent), 1f))
        using (SolidBrush mb = new SolidBrush(Accent))
        {
            mp.DashStyle = DashStyle.Dash;
            for (int i = 0; i < cycles.Count; i++)
            {
                Cycle c = cycles[i];
                if (c.Full < t0 || c.Full > t1) continue;
                float x = X(r, c.Full, t0, span);
                if (dashes) g.DrawLine(mp, x, r.Top + 1, x, r.Bottom);
                float y = Y(r, c.Peak);
                g.FillEllipse(mb, x - 2.3f, y - 2.3f, 4.6f, 4.6f);
            }
        }

        // X 轴刻度
        using (StringFormat sf = new StringFormat())
        using (SolidBrush tb = new SolidBrush(t.TextSub))
        {
            // 范围越长，标签越省：6 小时只看时:分，一个月只看月-日
            string fmt = RangeHours <= 48 ? "HH:mm" : (RangeHours <= 336 ? "M-d HH:mm" : "M-d");
            for (int i = 0; i <= 3; i++)
            {
                DateTime tt = t0.AddSeconds(span * i / 3.0);
                string lab = i == 3 ? "现在" : tt.ToString(fmt);
                float x = r.Left + r.Width * i / 3f;
                // 首尾刻度各往内收，否则文字会顶到裁剪边界外被切掉
                RectangleF box;
                if (i == 0) { sf.Alignment = StringAlignment.Near; box = new RectangleF(x, r.Bottom + 6, 90, 14); }
                else if (i == 3) { sf.Alignment = StringAlignment.Far; box = new RectangleF(x - 90, r.Bottom + 6, 90, 14); }
                else { sf.Alignment = StringAlignment.Center; box = new RectangleF(x - 45, r.Bottom + 6, 90, 14); }
                g.DrawString(lab, S70, tb, box, sf);
            }
        }

        // 悬停：十字线 + 提示框
        if (hoverIdx >= 0 && hoverIdx < drawn.Count)
        {
            PointF p = drawn[hoverIdx];
            using (Pen hp = new Pen(Color.FromArgb(70, t.TextSub), 1f))
                g.DrawLine(hp, p.X, r.Top, p.X, r.Bottom);
            using (SolidBrush hb = new SolidBrush(t.Card)) g.FillEllipse(hb, p.X - 4.5f, p.Y - 4.5f, 9f, 9f);
            using (Pen hp2 = new Pen(Good, 2f)) g.DrawEllipse(hp2, p.X - 4f, p.Y - 4f, 8f, 8f);

            string txt = drawnAt[hoverIdx].ToString("M-d HH:mm") + " · " + drawnLvl[hoverIdx] + "%";
            SizeF sz = g.MeasureString(txt, S76);
            float bw = sz.Width + 16, bh = 21;
            float bx = p.X - bw / 2f;
            if (bx < r.Left) bx = r.Left;
            if (bx + bw > r.Right) bx = r.Right - bw;
            float by = p.Y - bh - 8;
            if (by < r.Top + 2) by = Math.Min(p.Y + 8, r.Bottom - bh - 2);

            using (GraphicsPath tp = IconCache.Round(new RectangleF(bx, by, bw, bh), 6))
            {
                using (SolidBrush bb = new SolidBrush(t.Card)) g.FillPath(bb, tp);
                using (Pen bp = new Pen(t.Border, 1f)) g.DrawPath(bp, tp);
            }
            using (SolidBrush tb = new SolidBrush(t.TextMain))
                g.DrawString(txt, S76, tb, bx + 8, by + 5);
        }
    }

    static void Center(Graphics g, string s, Color c, Font f, Rectangle r, int dy)
    {
        using (SolidBrush b = new SolidBrush(c))
        using (StringFormat sf = new StringFormat())
        {
            sf.Alignment = StringAlignment.Center;
            sf.LineAlignment = StringAlignment.Center;
            g.DrawString(s, f, b, new RectangleF(r.Left, r.Top + dy, r.Width, r.Height), sf);
        }
    }

    // 把每个充电区间在图上再描一层蓝。Cycle 的 StartIdx..FullIdx 就是
    // 「开始上升 → 到顶」的原始行范围，直接用原始行，不受抽稀影响。
    // 蓝色取 Accent，和托盘图标充电时的旋转圈同一个值（76,154,255）。
    void DrawChargeSpans(Graphics g, DateTime t0, double span, Rectangle r)
    {
        if (cycles.Count == 0) return;
        DateTime t1 = t0.AddSeconds(span);
        using (Pen cp = new Pen(Accent, 2f))
        using (SolidBrush db = new SolidBrush(Accent))
        {
            cp.StartCap = LineCap.Round;
            cp.EndCap = LineCap.Round;
            cp.LineJoin = LineJoin.Round;
            for (int k = 0; k < cycles.Count; k++)
            {
                Cycle c = cycles[k];
                if (c.StartIdx < 0 || c.FullIdx <= c.StartIdx || c.StartIdx >= rows.Count) continue;
                if (c.Full < t0 || c.Start > t1) continue;   // 整段在窗口外

                using (GraphicsPath p = new GraphicsPath())
                {
                    int cnt = 0, end = Math.Min(c.FullIdx, rows.Count - 1);
                    float px = 0f, py = 0f;
                    for (int i = c.StartIdx; i <= end; i++)
                    {
                        if (rows[i].T < t0 || rows[i].T > t1) continue;
                        float x = X(r, rows[i].T, t0, span);
                        float y = Y(r, rows[i].Lvl);
                        if (cnt == 0) { px = x; py = y; cnt = 1; continue; }
                        p.AddLine(px, py, x, y);
                        px = x; py = y; cnt++;
                    }
                    // 只有一个点画不出线（刚插上电就进窗口），用小圆点代替
                    if (cnt >= 2) g.DrawPath(cp, p);
                    else if (cnt == 1) g.FillEllipse(db, px - 1.6f, py - 1.6f, 3.2f, 3.2f);
                }
            }
        }
    }

    void AddPoint(Rectangle r, HistRow row, DateTime t0, double span)
    {
        float x = X(r, row.T, t0, span);
        drawn.Add(new PointF(x, Y(r, row.Lvl)));
        drawnAt.Add(row.T);
        drawnLvl.Add(row.Lvl);
    }

    static float X(Rectangle r, DateTime t, DateTime t0, double span)
    {
        double f = (t - t0).TotalSeconds / span;
        if (f < 0) f = 0;
        if (f > 1) f = 1;
        return r.Left + (float)(r.Width * f);
    }

    int yLo = 0, yHi = 100;

    float Y(Rectangle r, int lvl)
    {
        if (yHi <= yLo) return r.Bottom;
        float f = (lvl - yLo) / (float)(yHi - yLo);
        if (f < 0f) f = 0f;
        if (f > 1f) f = 1f;
        return r.Bottom - r.Height * f;
    }

    // 一律按小时说，不折成天。
    // 「约 5 天」量的是累计在线时长，不是日历天数 —— 用户会误以为是 5 个自然日。
    // 写成 120.3 小时就不会有这个歧义：小时只能是累计值。
    static string Dur(TimeSpan ts)
    {
        if (ts.TotalMinutes < 1) return "不到 1 分钟";
        if (ts.TotalHours < 1) return (int)ts.TotalMinutes + " 分钟";
        return ts.TotalHours.ToString("0.0") + " 小时";
    }

    static string Dur2(double hours) { return Dur(TimeSpan.FromHours(hours)); }

    // 预计还能撑多久
    static string Rem(double h)
    {
        if (h < 1) return "不到 1 小时";
        return "约 " + h.ToString("0.0") + " 小时";
    }

    // 指标下面的小字：只保留 "13.5 小时" 这种短格式，三列并排时放得下
    static string H1(double hours)
    {
        return hours.ToString("0.0") + " 小时";
    }

    // 仅 --stats --fake 用：造一段充放假数据，专门用来检验循环算法和版面。
    // 正常运行时 Fake 永远是 null，读的还是真实 stats.csv。
    public static List<HistRow> Fake;
    // 仅 --stats/--stats-show 用：--days=N 指定默认时间范围
    public static int PreviewDays;
    // 仅 --stats 用：把「预计剩余可用」的说明卡画出来，方便截图检查字号和排版
    public static bool ShowHelp;
    // 仅 --stats 用：把「历史平均续航」的说明卡画出来
    public static bool ShowAvgHelp;

    public static List<HistRow> MakeFake(string dev, int days)
    {
        if (days < 1) days = 1;
        List<HistRow> list = new List<HistRow>();
        DateTime t = DateTime.Now.AddDays(-days).AddMinutes(30);
        DateTime end = DateTime.Now.AddMinutes(-3);
        Random rnd = new Random(11);
        int lvl = 88;
        bool chg = false;

        // 长范围用更粗的采样步长，不然一个月要生成四万多行，纯粹浪费
        double stepMin = days > 14 ? 12 : 4;
        double dropChance = days > 14 ? 0.50 : 0.45;

        while (t < end)
        {
            HistRow r = new HistRow();
            r.T = t; r.Dev = dev; r.Lvl = lvl;
            list.Add(r);
            t = t.AddMinutes(stepMin);
            if (chg)
            {
                lvl += 3;
                if (lvl >= 100) { lvl = 100; chg = false; }
            }
            else
            {
                if (rnd.Next(100) < dropChance * 100) lvl--;
                if (lvl <= 15) { lvl = 15; chg = true; }
            }
        }
        return list;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && fade != null) fade.Dispose();
        base.Dispose(disposing);
    }
}

// =====================================================================
//  托盘右键菜单
//  WinForms 自带的 ContextMenuStrip 用的是系统经典菜单外观：直角、灰底、
//  不跟随应用主题。这里换成完全自绘的弹层 —— 圆角、浅/深色跟随应用内
//  的主题开关、圆角悬停条、细线图标，视觉语言和详情面板保持一致。
// =====================================================================
sealed class TrayMenu : Form
{
    public const int W = 240;
    const int RAD = 12;        // 外框圆角，和面板的 14 属于同一套尺度
    const int PADV = 6;        // 首/末项与边框的间距
    const int ITEM_H = 34;     // 单项高度（Win11 是 32~36）
    const int SEP_H = 13;      // 分隔线占位高度
    const int PADH = 5;        // 悬停条左右内缩
    const int ICON_X = 15;     // 图标/勾选框左边距
    const int TEXT_X = 40;     // 文字左边距（给图标列留位）

    static readonly Font FM = new Font("Segoe UI", 9.4f);
    static readonly StringFormat SFV = new StringFormat(StringFormat.GenericTypographic);
    static readonly Color Accent = Color.FromArgb(62, 207, 142);

    static TrayMenu()
    {
        SFV.LineAlignment = StringAlignment.Center;
        SFV.FormatFlags = StringFormatFlags.NoWrap;
        SFV.Trimming = StringTrimming.None;
    }

    sealed class Mi
    {
        public string Text;
        public int Icon;        // 0 无 1 刷新 2 趋势 3 勾选框 4 文件夹 5 电源
        public bool Checked;
        public bool Enabled = true;
        public bool Sep;
        public Action Act;
    }

    readonly TrayApp app;
    readonly List<Mi> items = new List<Mi>();
    int hover = -1;              // 当前高亮项（鼠标悬停或键盘选择）
    DateTime shownAt = DateTime.MinValue;
    int H;

    public TrayMenu(TrayApp a)
    {
        app = a;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        BackColor = Color.FromArgb(32, 34, 38);   // 只在极端情况下露出来

        BuildItems();
        H = HeightOf();
        ClientSize = new Size(W, H);
        ApplyRegion();
    }

    void BuildItems()
    {
        items.Add(Item("立即刷新", 1, false, true, delegate
        {
            if (app != null) app.RequestRefresh(true);
        }));
        items.Add(Item("查看详细数据", 2, false, true, delegate
        {
            if (app != null) app.ShowPanel(true);
        }));
        items.Add(Sep());
        items.Add(Item("开机自启动", 3, app != null && app.IsAutoStart(), true, delegate
        {
            if (app == null) return;
            app.SetAutoStart(!app.IsAutoStart());
            app.PanelNotifyDataChanged();
        }));
        items.Add(Item("打开数据文件夹", 4, false, true, delegate
        {
            if (app == null) return;
            // 直接开文件夹而不是选中某个文件：现在这里面有两个 CSV
            // （history.csv 最近 7 天、stats.csv 长期统计），选谁都像偏心
            try { Process.Start("explorer.exe", "\"" + Path.GetDirectoryName(app.Hist.FilePath) + "\""); }
            catch { }
        }));
        items.Add(Sep());
        items.Add(Item("DeviceBattery v" + TrayApp.Version, 0, false, false, null));
        items.Add(Item("退出", 5, false, true, delegate
        {
            if (app != null) app.Quit();
        }));
    }

    static Mi Item(string text, int icon, bool chk, bool en, Action act)
    {
        Mi m = new Mi();
        m.Text = text;
        m.Icon = icon;
        m.Checked = chk;
        m.Enabled = en;
        m.Act = act;
        return m;
    }

    static Mi Sep()
    {
        Mi m = new Mi();
        m.Sep = true;
        m.Enabled = false;
        return m;
    }

    int HeightOf()
    {
        int h = PADV * 2;
        for (int i = 0; i < items.Count; i++) h += items[i].Sep ? SEP_H : ITEM_H;
        return h;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ClassStyle |= 0x00020000;   // CS_DROPSHADOW：让系统给一圈投影
            return cp;
        }
    }

    void ApplyRegion()
    {
        using (GraphicsPath rp = IconCache.Round(new RectangleF(0, 0, W, H), RAD))
        {
            Region old = Region;
            Region = new Region(rp);
            if (old != null) old.Dispose();
        }
    }

    // 托盘在屏幕右下角，所以默认向上弹；贴边会自动翻转 / 内收，绝不出屏
    public void ShowAtCursor()
    {
        Point p = Cursor.Position;
        Rectangle wa = Screen.FromPoint(p).WorkingArea;
        int x = p.X - 24;
        int y = p.Y - H - 10;
        if (x + W > wa.Right - 8) x = wa.Right - W - 8;
        if (x < wa.Left + 8) x = wa.Left + 8;
        if (y < wa.Top + 8) y = p.Y + 14;
        if (y + H > wa.Bottom - 8) y = wa.Bottom - H - 8;

        Location = new Point(x, y);
        Show();
        BringToFront();
        Activate();
        Invalidate();
    }

    protected override void OnShown(EventArgs e)
    {
        shownAt = DateTime.Now;
        base.OnShown(e);
    }

    // 点别处就收起。刚显示时系统可能先给一次失活，留一点宽限
    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if ((DateTime.Now - shownAt).TotalMilliseconds < 300) return;
        Close();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) { Close(); return true; }
        if (keyData == Keys.Down) { MoveSel(1); return true; }
        if (keyData == Keys.Up) { MoveSel(-1); return true; }
        if (keyData == Keys.Enter || keyData == Keys.Space)
        {
            if (hover >= 0) Activate(hover);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    void MoveSel(int dir)
    {
        int n = items.Count;
        int i = hover;
        for (int k = 0; k < n; k++)
        {
            i += dir;
            if (i < 0) i = n - 1;
            if (i >= n) i = 0;
            if (!items[i].Sep && items[i].Enabled) { hover = i; Invalidate(); return; }
        }
    }

    int ItemAt(int y)
    {
        int cy = PADV;
        for (int i = 0; i < items.Count; i++)
        {
            int h = items[i].Sep ? SEP_H : ITEM_H;
            if (y >= cy && y < cy + h) return items[i].Sep ? -1 : i;
            cy += h;
        }
        return -1;
    }

    void Activate(int i)
    {
        if (i < 0 || i >= items.Count) return;
        Mi m = items[i];
        if (!m.Enabled || m.Act == null) return;
        // 先关自己再执行动作：否则「查看详细数据」弹出的面板会被
        // 菜单关闭时的失活事件连带收起来
        Action a = m.Act;
        Close();
        a();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int i = ItemAt(e.Y);
        if (i != hover)
        {
            hover = i;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hover != -1) { hover = -1; Invalidate(); }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;
        Activate(ItemAt(e.Y));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        float p = app != null ? app.ThemeP : 0f;
        Draw(e.Graphics, Theme.Mix(Theme.Light(), Theme.DarkT(), p));
    }

    // 独立成公开方法：--menu 预览可以把同一份绘制离屏渲染成 PNG
    public void Draw(Graphics g, Theme t)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        // 表面用「卡片」那一档颜色：浅色是白、深色是略亮于面板的灰
        using (GraphicsPath bp = IconCache.Round(new RectangleF(0.5f, 0.5f, W - 1f, H - 1f), RAD))
        {
            using (SolidBrush b = new SolidBrush(t.Card)) g.FillPath(b, bp);
            using (Pen pn = new Pen(t.Border, 1f)) g.DrawPath(pn, bp);
        }

        int y = PADV;
        for (int i = 0; i < items.Count; i++)
        {
            Mi m = items[i];
            if (m.Sep)
            {
                using (Pen sp = new Pen(t.Border, 1f))
                    g.DrawLine(sp, TEXT_X - 24, y + SEP_H / 2f, W - 16, y + SEP_H / 2f);
                y += SEP_H;
                continue;
            }

            bool hot = (i == hover) && m.Enabled;
            if (hot)
            {
                using (GraphicsPath hp = IconCache.Round(
                           new RectangleF(PADH, y + 2f, W - PADH * 2, ITEM_H - 4f), 7f))
                using (SolidBrush hb = new SolidBrush(Blend(t.Hover, t.TextSub, 0.07f)))
                    g.FillPath(hb, hp);
            }

            Color fg = m.Enabled ? t.TextMain : t.TextSub;
            if (m.Icon == 3) DrawCheck(g, t, y, m.Checked);
            else if (m.Icon > 0) DrawGlyph(g, fg, m.Icon, ICON_X, y + (ITEM_H - 15) / 2f);

            using (SolidBrush tb = new SolidBrush(fg))
                g.DrawString(m.Text, FM, tb,
                    new RectangleF(TEXT_X, y, W - TEXT_X - 12, ITEM_H), SFV);

            y += ITEM_H;
        }
    }

    static void DrawCheck(Graphics g, Theme t, int itemY, bool on)
    {
        float s = 15f;
        RectangleF box = new RectangleF(ICON_X, itemY + (ITEM_H - s) / 2f, s, s);
        using (GraphicsPath sp = IconCache.Round(box, 4f))
        {
            if (on)
            {
                using (SolidBrush fb = new SolidBrush(Accent)) g.FillPath(fb, sp);
            }
            using (Pen bp = new Pen(on ? Accent : Blend(t.Border, t.TextSub, 0.45f), 1.3f)) g.DrawPath(bp, sp);
        }
        if (!on) return;
        using (Pen ck = new Pen(Color.White, 1.8f))
        {
            ck.StartCap = LineCap.Round;
            ck.EndCap = LineCap.Round;
            float x = box.X, y = box.Y;
            g.DrawLine(ck, x + 3.6f, y + 7.6f, x + 6.2f, y + 10.2f);
            g.DrawLine(ck, x + 6.2f, y + 10.2f, x + 11.2f, y + 4.6f);
        }
    }

    // 在两个颜色之间插值：让悬停条/复选框边框能比主题里的基础色更有存在感，
    // 又不脱离同一套配色
    static Color Blend(Color a, Color b, float k)
    {
        k = Math.Max(0f, Math.Min(1f, k));
        return Color.FromArgb(
            (int)(a.A + (b.A - a.A) * k),
            (int)(a.R + (b.R - a.R) * k),
            (int)(a.G + (b.G - a.G) * k),
            (int)(a.B + (b.B - a.B) * k));
    }

    // 统一 15×15 画布、1.4px 圆头细线：和面板里那几个图标是同一套笔触
    static void DrawGlyph(Graphics g, Color c, int kind, float x, float y)
    {
        using (Pen p = new Pen(c, 1.4f))
        {
            p.StartCap = LineCap.Round;
            p.EndCap = LineCap.Round;
            p.LineJoin = LineJoin.Round;

            if (kind == 1)          // 刷新：一段圆弧 + 箭头
            {
                g.DrawArc(p, new RectangleF(x + 2.6f, y + 2.8f, 9.8f, 9.8f), 35, 285);
                g.DrawLine(p, x + 11.2f, y + 1.4f, x + 13.1f, y + 4.6f);
                g.DrawLine(p, x + 13.1f, y + 4.6f, x + 9.7f, y + 4.9f);
            }
            else if (kind == 2)     // 趋势：三根高度不同的柱
            {
                g.DrawLine(p, x + 3.4f, y + 6.2f, x + 3.4f, y + 12.2f);
                g.DrawLine(p, x + 7.5f, y + 3.2f, x + 7.5f, y + 12.2f);
                g.DrawLine(p, x + 11.6f, y + 8.4f, x + 11.6f, y + 12.2f);
            }
            else if (kind == 4)     // 文件夹
            {
                using (GraphicsPath fp = IconCache.Round(new RectangleF(x + 1.6f, y + 4.2f, 12f, 9.2f), 2.2f))
                    g.DrawPath(p, fp);
                g.DrawLine(p, x + 2.7f, y + 4.4f, x + 2.7f, y + 2.6f);
                g.DrawLine(p, x + 2.7f, y + 2.6f, x + 6.4f, y + 2.6f);
                g.DrawLine(p, x + 6.4f, y + 2.6f, x + 8.0f, y + 4.4f);
            }
            else if (kind == 5)     // 电源
            {
                g.DrawArc(p, new RectangleF(x + 2.6f, y + 3.0f, 9.8f, 9.8f), -55, 290);
                g.DrawLine(p, x + 7.5f, y + 1.8f, x + 7.5f, y + 6.8f);
            }
        }
    }

    // ---- 实测：真的把菜单显示出来 1.2 秒并截屏（--menu-show），
    //      用来确认圆角裁剪、系统投影、贴边定位在真实桌面上是对的 ----
    public static void LiveShot(string path)
    {
        TrayMenu tm = new TrayMenu(null);
        tm.ShowAtCursor();
        DateTime t0 = DateTime.Now;
        while ((DateTime.Now - t0).TotalMilliseconds < 1200)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }
        Rectangle b = tm.Bounds;
        b.Inflate(26, 26);
        Rectangle wa = Screen.FromPoint(new Point(b.Left, b.Top)).Bounds;
        b.Intersect(wa);
        using (Bitmap bmp = new Bitmap(Math.Max(1, b.Width), Math.Max(1, b.Height)))
        {
            using (Graphics g = Graphics.FromImage(bmp))
                g.CopyFromScreen(b.Left, b.Top, 0, 0, bmp.Size);
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
        tm.Close();
    }

    // ---- 预览：把浅/深两版菜单并排渲染成一张图（--menu） ----
    // 用矢量 2 倍出图，方便看清圆角、描边和图标笔触（比截屏放大更干净）
    public static void RenderSheet(string path)
    {
        const int gap = 28;
        const float sc = 2f;
        int cw = W;
        TrayMenu sample = new TrayMenu(null);
        int ch = sample.H;
        using (Bitmap bmp = new Bitmap((int)((cw * 2 + gap + 48) * sc), (int)((ch + 78) * sc)))
        {
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                using (LinearGradientBrush bg = new LinearGradientBrush(
                           new Rectangle(0, 0, bmp.Width, bmp.Height),
                           Color.FromArgb(58, 62, 70), Color.FromArgb(26, 28, 33), 35f))
                    g.FillRectangle(bg, 0, 0, bmp.Width, bmp.Height);

                Theme[] th = new Theme[] { Theme.Light(), Theme.DarkT() };
                string[] lb = new string[] { "浅色（跟随应用）", "深色（第二项为悬停）" };
                for (int i = 0; i < 2; i++)
                {
                    int x = 24 + i * (cw + gap);
                    int y = 48;
                    sample.hover = i == 1 ? 1 : -1;   // 深色那版展示悬停条的观感
                    g.TranslateTransform(x * sc, y * sc);
                    g.ScaleTransform(sc, sc);
                    sample.Draw(g, th[i]);
                    g.ResetTransform();
                    using (SolidBrush tb = new SolidBrush(Color.FromArgb(215, 220, 228)))
                    using (Font lf = new Font("Microsoft YaHei UI", 9.5f))
                        g.DrawString(lb[i], lf, tb, x * sc, (y - 26) * sc);
                }
            }
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
        sample.Dispose();
    }
}

// =====================================================================
//  托盘应用
// =====================================================================
sealed class TrayApp : ApplicationContext
{
    public const string Version = "1.10.0";
    public const string RunName = "DeviceBattery";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    NotifyIcon msIcon, kbIcon;
    Timer pulse, traceTick;
    SyncForm syncer;
    DeviceWatcher watcher;
    DetailPanel panel;
    StatsPanel stats;

    public MsInfo Ms = new MsInfo();
    public KbInfo Kb = new KbInfo();
    public DateTime LastRead = DateTime.MinValue;
    // 各设备「最后一次真正读到数」的时间：无线设备深度休眠时接收器会返回空，
    // 靠这两个时间把「刚才的值」和「很久以前的值」区分开
    public DateTime MsAt = DateTime.MinValue;
    public DateTime KbAt = DateTime.MinValue;
    // 键盘「离线」从什么时候开始的（is_online=false 的起点），目前只写进 trace 供排查
    DateTime kbOfflineSince = DateTime.MinValue;
    // 最后一次「确认键盘真的在响应」的时间（is_online=true 或电量发生变化）。
    // 关机后驱动仍回缓存值，「读得到」不等于「测得准」；只有这个时间能说明数据有多旧。
    // 必须持久化：否则重启程序后会把几小时前的旧值显示成「刚刚」。
    DateTime kbLastOnline = DateTime.MinValue;
    DateTime lastKbSave = DateTime.MinValue;
    bool kbLastDirty;
    // 鼠标最后一次确认读到有效电量。关机后接收器只回全零，这个时刻就不再前进 ——
    // 它同时是「未活跃多久了」和「超过多久算断开」的唯一依据。
    DateTime msLastOk = DateTime.MinValue;
    // 鼠标从「读得到」变成「读不到」的时刻，用来决定未活跃初期要不要快轮询
    DateTime msIdleSince = DateTime.MinValue;
    bool msLastDirty;
    // 上次读到的电量也存一份：否则程序重启时鼠标正好关着，
    // 就只能显示「等待首次读数」，而你上次明明看到过 71%。
    int msLastPct = -1;
    public bool AutoStartChecked;
    public float ThemeP;
    public History Hist = new History();
    public StatsStore Stats = new StatsStore();

    int busy;
    int pendingFlag;   // 有一轮读取期间被丢弃的刷新请求，结束后要补跑
    DateTime lastDriverTry = DateTime.MinValue;
    DateTime lastLoopStart = DateTime.MinValue;
    bool hadPort;
    // 键盘「一点数据都读不到」从什么时候开始（用于 90 秒后补一次轮询）
    DateTime kbEmptySince = DateTime.MinValue;
    // 鼠标连续读空的次数：接收器关了会稳定回全零，连空 2 轮就认定鼠标已关机
    int msBad;
    int kbBad;
    public static bool TraceOn = true;   // 默认开启轻量日志，出问题时可直接回溯
    public static bool NoState;          // --capture 用：只读状态，不回写注册表
    static readonly object traceLock = new object();
    // 日志先攒在内存里：以前每轮读一次就 打开→写一行→关闭 一次文件，
    // 12 秒一次、永不停止，既吵醒磁盘又让杀软反复扫。改成攒够 4KB / 每 15 秒落一次。
    static readonly StringBuilder traceBuf = new StringBuilder();
    static DateTime traceFlushedAt = DateTime.MinValue;

    public static void Trace(string s)
    {
        if (!TraceOn) return;
        bool due;
        lock (traceLock)
        {
            traceBuf.Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append(' ').Append(s).Append("\r\n");
            due = traceBuf.Length >= 4096 || (DateTime.Now - traceFlushedAt).TotalSeconds >= 15;
        }
        if (due) FlushTrace();
    }

    // 定时器（UI 线程，15 秒一次）和退出路径都会调它；没内容时直接返回，不碰磁盘
    public static void FlushTrace()
    {
        lock (traceLock)
        {
            if (traceBuf.Length == 0) return;
            try
            {
                string f = Store.PathOf("trace.log");
                FileInfo fi = new FileInfo(f);
                if (fi.Exists && fi.Length > 400 * 1024) RotateTrace(f);
                File.AppendAllText(f, traceBuf.ToString(), Encoding.UTF8);
            }
            catch { }
            traceBuf.Clear();
            traceFlushedAt = DateTime.Now;
        }
    }

    // 轮转时保留后半段（含最近的现场），而不是整份删掉 —— 删掉往往正好丢掉出事前那段
    static void RotateTrace(string f)
    {
        try
        {
            string all = File.ReadAllText(f, Encoding.UTF8);
            int cut = all.Length / 2;
            int nl = all.IndexOf('\n', cut);
            if (nl > 0) cut = nl + 1;
            File.WriteAllText(f, all.Substring(cut), Encoding.UTF8);
        }
        catch { try { File.Delete(f); } catch { } }
    }

    // 设备在位指纹：鼠标接口能不能打开 + 驱动里还看不看得见接收器。
    // 一旦变化就说明发生了插拔，立刻强制重读一轮。
    int lastPresence = -1;

    public TrayApp()
    {
        ThemeP = Theme.LoadDark() ? 1f : 0f;
        Hist.Load();
        Stats.Load(Hist);              // 首次运行会用 history.csv 补种，升级当天不会看到空图
        kbLastOnline = LoadKbLast();   // 续上上次运行的最后活跃时间，别把旧值当新的
        kbLastDirty = true;            // 首轮就把基准落盘，这样下次启动能接着算，而不是从 0 开始
        msLastOk = LoadTime("MsLast"); // 同理：鼠标上次读到数的时刻，重启后也要接着算
        msLastDirty = true;
        // 重启时鼠标如果正好关着，用上次的电量占位，别只显示「等待首次读数」。
        // 首轮读取会立刻纠正它，所以这里假定「接收器还在」是安全的。
        msLastPct = LoadInt("MsPct", -1);
        if (msLastPct >= 0) { Ms.Percent = msLastPct; Ms.Present = true; }

        syncer = new SyncForm();
        syncer.CreateControl();

        watcher = new DeviceWatcher();
        watcher.Changed += new EventHandler(OnDeviceChanged);
        StartShowListener();

        msIcon = new NotifyIcon();
        msIcon.Text = "鼠标 —";
        msIcon.Icon = IconCache.Get(false, -1, false);
        msIcon.MouseClick += new MouseEventHandler(OnTrayClick);
        msIcon.MouseUp += new MouseEventHandler(OnTrayUp);

        kbIcon = new NotifyIcon();
        kbIcon.Text = "键盘 —";
        kbIcon.Icon = IconCache.Get(true, -1, false);
        kbIcon.MouseClick += new MouseEventHandler(OnTrayClick);
        kbIcon.MouseUp += new MouseEventHandler(OnTrayUp);

        // 不用 NotifyIcon.ContextMenuStrip：系统菜单是 Win10 直角灰底，
        // 换成自绘的 TrayMenu（见类定义），颜色跟随应用主题
        msIcon.Visible = true;
        kbIcon.Visible = true;

        AutoStartChecked = IsAutoStart();

        pulse = new Timer();
        pulse.Interval = 12000;
        pulse.Tick += new EventHandler(OnPulse);
        pulse.Start();

        // trace 攒在内存里，靠这个 15 秒的节拍落盘；空闲时几乎不碰磁盘
        traceTick = new Timer();
        traceTick.Interval = 15000;
        traceTick.Tick += new EventHandler(delegate (object s, EventArgs e) { FlushTrace(); });
        traceTick.Start();

        RequestRefresh(false);

        // 启动后稍等再补一次（驱动刚起来时缓存可能还空）
        Timer warm = new Timer();
        warm.Interval = 6000;
        warm.Tick += new EventHandler(delegate (object s, EventArgs e)
        {
            warm.Stop();
            warm.Dispose();
            RequestRefresh(false);
        });
        warm.Start();
    }

    // ---------- 菜单 ----------
    TrayMenu menu;

    void ShowTrayMenu()
    {
        // 面板开着时先收起来：两个浮层叠在一起既不好看，也会互相抢焦点
        if (panel != null && panel.Visible) panel.Hide();
        if (menu != null) { try { menu.Close(); } catch { } menu = null; }

        TrayMenu m = new TrayMenu(this);
        m.FormClosed += new FormClosedEventHandler(delegate (object s, FormClosedEventArgs e)
        {
            if (menu == m) menu = null;
        });
        menu = m;
        m.ShowAtCursor();
        Trace("tray menu open (themeP=" + ThemeP.ToString("0.00") + ")");
    }

    void OnTrayClick(object s, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) ShowPanel(false);
    }

    // 右键走自绘菜单；系统不再挂 ContextMenuStrip，所以不会冒出那份 Win10 样式
    void OnTrayUp(object s, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right) ShowTrayMenu();
    }

    // 菜单要用的入口，收在这里，避免把 panel 字段暴露出去
    public void PanelNotifyDataChanged()
    {
        if (panel != null && panel.Visible) panel.NotifyDataChanged();
    }

    public void Quit()
    {
        Trace("exit from tray menu");
        ExitThread();
    }

    public const string ShowEventName = "Global\\DeviceBatteryTray_Show";
    EventWaitHandle showEvent;

    // 又双击了一次 exe：第二份实例会 Set 这个命名事件，这里把它翻成「把面板叫出来」。
    // 用事件而不是广播窗口消息 —— 广播在这台机器上实测收不到，事件是确定送达的。
    void StartShowListener()
    {
        try { showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName); }
        catch { return; }   // 建不了就退化成「双击无反应」，但不影响主功能

        Thread th = new Thread(delegate ()
        {
            while (true)
            {
                try { showEvent.WaitOne(); }
                catch { return; }
                try
                {
                    Trace("second instance -> show panel");
                    syncer.BeginInvoke((MethodInvoker)delegate { ShowPanel(true); });
                }
                catch { }
            }
        });
        th.IsBackground = true;
        th.Name = "DeviceBattery-show";
        th.Start();
    }

    public void ShowPanel(bool force)
    {
        // 菜单还开着就点左键（或菜单里选了「查看详细数据」）：先把菜单收掉，
        // 两个 TopMost 浮层不会互相压着
        if (menu != null) { try { menu.Close(); } catch { } menu = null; }
        if (!force && Reader.FullscreenActive()) return;
        if (panel == null)
        {
            panel = new DetailPanel(this);
            panel.FormClosed += new FormClosedEventHandler(delegate (object s, FormClosedEventArgs e) { panel = null; });
        }
        if (panel.Visible) { panel.Hide(); return; }
        panel.SetTheme(ThemeP);
        panel.ShowNearTray();
        // 点开面板时，如果手上的数据已经超过 4 秒，立刻补读一次。
        // 不然刚打开看到的是上一轮（最长 12 秒前）的状态，容易让人以为「怎么没变」。
        if (MsAt == DateTime.MinValue || (DateTime.Now - MsAt).TotalSeconds > 4) RequestRefresh(false);
    }

    // ---------- 刷新 ----------
    void OnPulse(object s, EventArgs e) { RequestRefresh(false); }

    // force=true：手动刷新 / 检测到插拔，跳过所有节流，直接补一次无线轮询
    public void RequestRefresh(bool force)
    {
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
        {
            // 正在读的时候来了新请求：不能直接 return（那样点刷新就「没反应」），
            // 记个标记，本轮结束后立刻补跑一次
            if (force) pendingForce = true;
            Interlocked.Exchange(ref pendingFlag, 1);
            return;
        }
        ThreadPool.QueueUserWorkItem(delegate (object st) { DoWork(force); });
    }

    volatile bool pendingForce;

    void DoWork(bool force)
    {
        try
        {
            if (pendingForce) { force = true; pendingForce = false; }

            // 驱动保活
            bool port = Reader.PortReady();
            if (!port && (DateTime.Now - lastDriverTry).TotalSeconds > 45)
            {
                lastDriverTry = DateTime.Now;
                port = Reader.EnsureDriver(3000);
            }

            // 只在驱动「刚起来」时补一次轮询开关。
            // 以前是每 45 秒 + 每次手动刷新都补，结果驱动重建缓存，
            // 键盘槽位一瞬间变空 —— 这就是「点刷新反而显示接收器无数据」的原因。
            if (port && !hadPort)
            {
                Reader.StartWirelessLoop();
                lastLoopStart = DateTime.Now;
            }
            hadPort = port;

            MsInfo ms = Reader.ReadMouse(msBad == 0 ? 3 : 1);
            // 只在「第一次读空」时多试两次，排除无线切信道的偶发空包；
            // 已经确认断了之后每轮只探一次，别让接收器指示灯一直闪。
            if (!ms.Ok && ms.Present && msBad == 0)
            {
                ms = RetryMouse(ms);
                Trace("mouse retry -> ok=" + ms.Ok + " pct=" + ms.Percent);
            }

            KbInfo kb = Reader.ReadKeyboard(port);   // 复用上面的探测结果，不再重复两次 TCP 尝试

            // 长时间一点数据都读不到，才补一次轮询；正常有数据时绝不打扰驱动。
            // 注意这里不能重置 kbEmptySince —— 它同时是「断开」的计时起点，
            // 每 60 秒清零一次会让断开永远判不出来。
            if (port && !kb.Ok && kb.DanglePresent)
            {
                if (kbEmptySince == DateTime.MinValue) kbEmptySince = DateTime.Now;
                else if ((DateTime.Now - kbEmptySince).TotalSeconds > 60 &&
                         (DateTime.Now - lastLoopStart).TotalSeconds > 60)
                {
                    Reader.StartWirelessLoop();
                    lastLoopStart = DateTime.Now;
                    Trace("kb still empty -> resend loop");
                }
            }
            else if (kb.Ok) kbEmptySince = DateTime.MinValue;

            // 连续读空计数放在后台线程里做，重读次数 / 快速重试都靠它
            if (ms.Ok) msBad = 0; else if (ms.Present) msBad++;
            if (kb.Ok) kbBad = 0; else if (kb.DriverUp && kb.DanglePresent) kbBad++;

            Trace(string.Format("poll force={0} port={1} | mouse ok={2} pct={3} present={4} msBad={11} off={12} chg={13} | kb ok={6} pct={7} online={8} empty={9} dangle={10} | err='{5}'",
                force, port, ms.Ok, ms.Percent, ms.Present, Reader.LastMouseError + " hex=" + Reader.LastMouseHex,
                kb.Ok, kb.Percent, kb.Online, kb.CacheEmpty, kb.DanglePresent,
                msBad, MsOffline, Ms.Charging));

            // ---- 插拔检测 ----
            // 鼠标接口打不开 = 接收器被拔掉；驱动里看不到接收器 = 键盘接收器被拔掉。
            // 注意「休眠」不会改变在位状态（句柄照样能打开），所以这里不会误报。
            int presence = (ms.Present ? 1 : 0) | (kb.DanglePresent ? 2 : 0);
            bool plugChanged = lastPresence >= 0 && presence != lastPresence;
            lastPresence = presence;

            if (plugChanged)
            {
                force = true;
                Reader.StartWirelessLoop();      // 插回来立刻催一次轮询
                lastLoopStart = DateTime.Now;
            }

            syncer.BeginInvoke((MethodInvoker)delegate { Apply(ms, kb); });

            // 插拔后再补读一轮：驱动要过一两百毫秒才把新设备写进列表
            if (plugChanged) ScheduleFollowUp();
            // 鼠标读空：2 秒后再确认一次，不用等下一轮 12 秒，
            // 这样关掉鼠标大概 5~6 秒就会翻成「已断开」；确认之后就不再骚扰接收器
            else if (!ms.Ok && ms.Present && msBad < 2) ScheduleQuickRepoll();
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref busy, 0);
            // 本轮期间被丢弃的请求在这里补跑，保证「点了刷新一定生效」
            if (Interlocked.Exchange(ref pendingFlag, 0) == 1) RequestRefresh(false);
        }
    }

    // 单次读空（无线休眠/切信道）会偶发，隔 700ms 再试，连续三轮都空才算真的断开
    MsInfo RetryMouse(MsInfo first)
    {
        MsInfo cur = first;
        for (int i = 0; i < 2 && !cur.Ok; i++)
        {
            Thread.Sleep(700);
            MsInfo n = Reader.ReadMouse(2);
            if (!n.Present) { cur = n; break; }   // 接收器被拔了，不用再试
            cur = n;
        }
        return cur;
    }

    // 读空后的快速复查：用线程池定时器（WinForms Timer 在工作线程上不会走消息泵，可能根本不触发）
    void ScheduleQuickRepoll()
    {
        if (quickRepollPending) return;
        quickRepollPending = true;
        System.Threading.Timer t = null;
        t = new System.Threading.Timer(delegate (object st)
        {
            if (t != null) t.Dispose();
            quickRepollPending = false;
            Trace("quick repoll");
            RequestRefresh(false);
        }, null, 1500, System.Threading.Timeout.Infinite);
    }

    bool quickRepollPending;

    void ScheduleFollowUp()
    {
        Timer t = new Timer();
        t.Interval = 1500;
        t.Tick += new EventHandler(delegate (object ss, EventArgs ee)
        {
            t.Stop();
            t.Dispose();
            RequestRefresh(true);
        });
        t.Start();
    }

    void Apply(MsInfo ms, KbInfo kb)
    {
        DateTime now = DateTime.Now;
        if (ms.Ok)
        {
            Ms = ms; MsAt = now;
            msLastOk = now; msLastDirty = true;   // 这条读数确认是新鲜的
            if (msLastPct != ms.Percent) { msLastPct = ms.Percent; msLastDirty = true; }
            msIdleSince = DateTime.MinValue;      // 回来了，退出未活跃
        }
        else
        {
            // 读失败时也要把「接收器还在不在」带过来，否则拔掉接收器界面还显示旧状态
            Ms.Present = ms.Present;
            Ms.Charging = false;
            // 接收器开着却回全零 = 鼠标关机 / 深度休眠。不再立刻喊断开：
            // 先记下从什么时候开始读不到，交给 MsIdle / MsOffline 按时间分档。
            if (ms.Present && msIdleSince == DateTime.MinValue) msIdleSince = now;
        }

        if (kb.Ok)
        {
            // 电量值变了 = 驱动确实重新测过，这一刻的数据必定新鲜
            if (Kb.Percent >= 0 && kb.Percent != Kb.Percent) { kbLastOnline = now; kbLastDirty = true; }
            Kb = kb; KbAt = now;
        }
        else
        {
            // 读空时不要用 -1 覆盖上一次的有效值，只更新「接收器还在不在」
            Kb.DriverUp = kb.DriverUp;
            Kb.DanglePresent = kb.DanglePresent;
            Kb.CacheEmpty = kb.CacheEmpty;
        }
        Kb.Ok = kb.Ok;

        // 键盘活跃状态：is_online 只用来「记最后一次活跃时间」，不再参与断开判定
        if (!kb.Ok) { }
        else if (kb.Online) { kbOfflineSince = DateTime.MinValue; kbLastOnline = now; kbLastDirty = true; }
        else if (kbOfflineSince == DateTime.MinValue) kbOfflineSince = now;

        // 只有真的读到数才更新「更新时间」，避免数值早就陈了、时间戳却一直在跳
        if (ms.Ok || kb.Ok) LastRead = now;

        // 只记录真正读到的新值，断线期间不能把旧值当新数据往趋势里塞
        if (ms.Ok && Ms.Percent >= 0) { Hist.Append("mouse", Ms.Percent); Stats.Append("mouse", Ms.Percent); }
        if (kb.Ok && Kb.Percent >= 0) { Hist.Append("keyboard", Kb.Percent); Stats.Append("keyboard", Kb.Percent); }
        RefreshDerived();

        UpdateTray();
        Trace("apply msOff=" + MsOffline + " msIdle=" + MsIdle + " kbOff=" + KbOffline + " kbSleep=" + KbSleeping + " tray='" + msIcon.Text + "'");

        // 轮询节奏。鼠标不活跃的头 90 秒用 3.5 秒快轮询 —— 这样你开关鼠标时
        // 最多 3~4 秒就会看到状态变化，接近「立刻」；之后再降到 8 秒，
        // 免得整夜关机时接收器指示灯一直闪。键盘休眠 20 秒，正常 12 秒。
        int want;
        if (MsOffline) want = 8000;
        else if (MsIdle)
            want = (DateTime.Now - msIdleSince).TotalSeconds < 90 ? 3500 : 8000;
        else if (KbSleeping) want = 20000;
        else want = 12000;
        if (pulse.Interval != want) pulse.Interval = want;

        SaveKbLast();

        if (panel != null && panel.Visible) panel.NotifyDataChanged();
        if (stats != null && stats.Visible) stats.NotifyDataChanged();
    }

    // 数值是不是很久没更新了（无线设备休眠时接收器不回应）
    public bool ForceStale; // 仅给 --capture --stale 预览排版用
    public bool ForceOffline; // 仅给 --capture --offline 预览排版用
    public bool ForceSleep;   // 仅给 --capture --sleep 预览「未活跃」排版用
    public bool ForceCharging; // 仅给 --capture --charge 预览充电动画用
    public bool ForceMsIdle;  // 仅给 --capture --msidle 预览鼠标「未活跃」排版用
    public bool Stale(bool isKb)
    {
        if (ForceStale) return true;
        DateTime at = isKb ? KbAt : MsAt;
        if (at == DateTime.MinValue) return false;
        return (DateTime.Now - at).TotalMinutes > 2;
    }

    void UpdateTray()
    {
        string msTxt = Clip("鼠标 " + MouseState());
        if (msIcon.Text != msTxt) msIcon.Text = msTxt;
        string kbTxt = Clip("键盘 " + KbState());
        if (kbIcon.Text != kbTxt) kbIcon.Text = kbTxt;

        // 断开时把电量条画空（传入 -1），一眼能看出不是实时值；休眠仍显示真实电量
        Icon a = IconCache.Get(false, MsOffline ? -1 : Ms.Percent, Ms.Charging);
        Icon b = IconCache.Get(true, KbOffline ? -1 : Kb.Percent, KbCharging);
        if (msIcon.Icon != a) msIcon.Icon = a;
        if (kbIcon.Icon != b) kbIcon.Icon = b;
    }

    string MouseState()
    {
        if (!Ms.Present) return "接收器未插入";
        if (MsOffline) return "已断开（上次 " + Pct(Ms.Percent) + "）";
        if (MsIdle) return Pct(Ms.Percent) + " 未活跃 · 数据 " + Ago(msLastOk);
        if (Ms.Charging) return Pct(Ms.Percent) + " 充电中";
        if (Stale(false)) return Pct(Ms.Percent) + " 无响应";
        return Pct(Ms.Percent);
    }

    string KbState()
    {
        if (!Kb.DriverUp) return "驱动未运行";
        if (!Kb.DanglePresent) return "接收器未插入";
        if (KbOffline) return "已断开（上次 " + Pct(Kb.Percent) + "）";
        if (KbSleeping) return Pct(Kb.Percent) + " 未活跃 · 数据 " + Ago(kbLastOnline);
        if (KbCharging) return Pct(Kb.Percent) + " 充电中";
        return Pct(Kb.Percent);
    }

    static string Pct(int v) { return v >= 0 ? v + "%" : "—"; }

    // 「这条读数有多旧」。给不出精确时刻（驱动不告诉我们缓存年龄），
    // 只能给最后一次确认新鲜的时间点，但这已经足够判断数据可不可信。
    public static string Ago(DateTime t)
    {
        if (t == DateTime.MinValue) return "时间未知";
        double s = (DateTime.Now - t).TotalSeconds;
        if (s < 0) s = 0;
        if (s < 60) return "1 分钟内";
        double m = s / 60;
        if (m < 60) return (int)m + " 分钟前";
        double h = m / 60;
        if (h < 24) return (int)h + " 小时前";
        return (int)(h / 24) + " 天前";
    }

    static string Clip(string s) { return s.Length > 63 ? s.Substring(0, 63) : s; }

    public int MsPercent { get { return Ms.Percent; } }
    public bool MsCharging { get { return ForceCharging || Ms.Charging; } }
    public bool MsPresent { get { return Ms.Present; } }
    public int KbPercent { get { return Kb.Percent; } }
    public bool KbDanglePresent { get { return Kb.DanglePresent; } }

    // 「现在读不到」这个事实本身。msBad>=2 才认，避免无线切信道的偶发空包。
    // 充电中读空是异常（一定有数据），不归到未活跃。
    bool MsReading
    {
        get
        {
            if (!Ms.Present) return false;
            if (Ms.Charging) return false;
            if (Ms.Percent < 0) return false;   // 从没读到过，谈不上「未活跃」
            return msBad >= 2;
        }
    }

    // 鼠标「未活跃」：接收器还在、以前读到过，但现在连续读空（关机 / 深度休眠）。
    // 跟键盘一个思路：先如实显示「上次读数 + 这条读数有多旧」，不急着下断开的结论。
    public bool MsIdle
    {
        get
        {
            if (ForceMsIdle) return true;
            if (ForceOffline || ForceStale) return false;
            if (!MsReading) return false;
            return (DateTime.Now - msLastOk).TotalMinutes <= MsIdleOfflineMin;
        }
    }

    // 「已断开」= 连续读空，并且已经超过 MsIdleOfflineMin 没有读到过任何新数据。
    // 关机不会立刻跳到这里：前 5 分钟走 MsIdle，显示上次读数和数据年龄。
    public bool MsOffline
    {
        get
        {
            if (ForceOffline) return true;
            if (ForceStale) return false;   // --stale 预览的是「无响应」，不是断开
            if (!MsReading) return false;
            return (DateTime.Now - msLastOk).TotalMinutes > MsIdleOfflineMin;
        }
    }

    // 未活跃多久之后翻成「已断开」。5 分钟足以覆盖「拿起来放一边」「去倒杯水」，
    // 又不至于真关机后要等太久才看到断开。
    public const int MsIdleOfflineMin = 5;

    // 键盘「断开」= 接收器还在、但连续 60 秒一点电量都读不到。
    // 实测：键盘关机后驱动照样稳定返回 pct=62 online=false（缓存不清），
    // 跟「休眠」在数据层面完全一样 —— 所以这里不再用 is_online 做任何超时兜底，
    // 那会在长时间闲置时误报「已断开」。关机和休眠统一由 KbSleeping 表达。
    public bool KbOffline
    {
        get
        {
            if (ForceStale || ForceOffline) return true;
            if (!Kb.DriverUp || !Kb.DanglePresent) return false;
            if (Kb.Percent < 0) return false;      // 还从没读到过，谈不上「断开」
            return kbEmptySince != DateTime.MinValue &&
                   (DateTime.Now - kbEmptySince).TotalSeconds > 60;
        }
    }

    // 键盘「未活跃」：能读到电量，但驱动说设备当前不活跃。
    // 实测「闲置休眠」和「关机」在这一层完全同形（都是 pct 有效 + is_online=false），
    // 驱动不会因为关机就清缓存 —— 所以这一态不区分二者，只表达「现在没在动」。
    public bool KbSleeping
    {
        get
        {
            if (ForceSleep) return true;
            if (ForceStale || ForceOffline) return false;
            if (KbOffline || !Kb.DriverUp) return false;
            return Kb.Ok && !Kb.Online && Kb.Percent >= 0;
        }
    }
    public bool KbDriverUp { get { return Kb.DriverUp; } }
    public DateTime KbLastOnline { get { return kbLastOnline; } }
    public DateTime MsLastOk { get { return msLastOk; } }

    // 键盘「充电中」是靠「10 分钟内电量涨了 2%」推的，要遍历历史。
    // 以前这是属性，绘制每帧、更新托盘每轮都会扫一遍 3000 行 —— 改成每轮读数后算一次存下来。
    bool kbCharging;
    public bool KbCharging { get { return kbCharging; } }

    // 面板每帧都要画趋势线：以前是每帧去锁里遍历最多 3000 行历史，
    // 动画期间 60 次/秒 × 2 台设备，纯白烧 CPU。改成每轮读数后算一次，绘制只读结果。
    List<PointF> seriesMs = new List<PointF>();
    List<PointF> seriesKb = new List<PointF>();
    int deltaMs = int.MinValue;
    int deltaKb = int.MinValue;

    void RefreshDerived()
    {
        seriesMs = Hist.Series("mouse", 6, 40);
        seriesKb = Hist.Series("keyboard", 6, 40);
        deltaMs = Hist.Delta1h("mouse", Ms.Percent);
        deltaKb = Hist.Delta1h("keyboard", Kb.Percent);
        kbCharging = Kb.Percent >= 0 && Hist.RoseRecently("keyboard", 10);
    }

    // 面板用它判断「是否正在刷新」，好在按钮上转圈
    public bool IsBusy { get { return busy != 0; } }

    public int Delta1h(bool isKb)
    {
        return isKb ? deltaKb : deltaMs;
    }

    public List<PointF> Series(bool isKb)
    {
        return isKb ? seriesKb : seriesMs;
    }

    public Rectangle PanelBounds
    {
        get { return panel != null ? panel.Bounds : new Rectangle(0, 0, DetailPanel.W, DetailPanel.H); }
    }

    public Rectangle StatsBounds
    {
        get { return stats != null ? stats.Bounds : Rectangle.Empty; }
    }

    public void ShowPanelNoAutoHide()
    {
        if (panel == null) panel = new DetailPanel(this);
        panel.NoAutoHide = true;
        panel.SetTheme(ThemeP);
        panel.ShowNearTray();
    }

    // ---------- 统计窗口 ----------
    // 从面板底部的「统计」按钮打开：左侧贴边显示，Owner = 面板。
    // 面板开着时让面板别自动收起，否则点一下统计、面板先没了。
    public void OpenStats()
    {
        if (stats != null && !stats.IsDisposed)
        {
            stats.Activate();
            return;
        }
        if (panel == null) return;

        StatsPanel sp = new StatsPanel(this);
        sp.FormClosed += new FormClosedEventHandler(delegate (object s, FormClosedEventArgs e)
        {
            if (stats == sp) stats = null;
            if (panel != null) panel.NoAutoHide = false;
        });
        stats = sp;
        panel.NoAutoHide = true;
        sp.ShowOwnedBy(panel);
        Trace("stats open");
    }

    // 面板收起：统计跟着收（它是面板的附属窗口，单独挂着没意义），
    // 同时把 NoAutoHide 复位，否则下次打开面板就再也不自动收起了。
    public void OnPanelHidden()
    {
        if (panel != null) panel.NoAutoHide = false;
        StatsPanel sp = stats;
        stats = null;
        if (sp != null) { try { sp.Close(); } catch { } }
    }

    void OnDeviceChanged(object s, EventArgs e)
    {
        // 系统发来了设备变更广播。USB 接收器拔插一定会触发；
        // 鼠标本体开关机通常不会（接收器本身没变），那种情况靠快轮询发现。
        // 打日志是为了以后能回头确认「某次到底有没有收到事件」。
        Trace("devchange -> recheck");
        // 400ms 先读一次（多半已经就绪），1.5 秒、4 秒再各补一次，
        // 覆盖「刚插上时 HID 接口还没 enumerate 完」那一小段。
        Recheck(400, 1500, 4000);
    }

    void Recheck(params int[] at)
    {
        if (at == null || at.Length == 0) return;
        Timer t = new Timer();
        int i = 0;
        t.Interval = at[0];
        t.Tick += new EventHandler(delegate (object ss, EventArgs ee)
        {
            i++;
            RequestRefresh(true);          // 插拔必须跳过节流，立刻读
            if (i >= at.Length) { t.Stop(); t.Dispose(); return; }
            t.Interval = Math.Max(150, at[i] - at[i - 1]);
        });
        t.Start();
    }

    // ---------- 主题 ----------
    public void ToggleTheme()
    {
        // 不能直接把 ThemeP 改成终点，否则面板拿到的起点就是终点，动画永远不触发
        float target = ThemeP > 0.5f ? 0f : 1f;
        Theme.SaveDark(target > 0.5f);
        if (panel != null && panel.Visible) panel.SetTheme(target);
        else ThemeP = target;
        if (stats != null && stats.Visible) stats.SetTheme(target);
    }

    // ---------- 键盘最后活跃时间（持久化） ----------
    // 存注册表而不是文件：量小、原子、不怕断电写坏。30 秒节流，没必要每秒写。
    const string StateKey = @"Software\DeviceBattery";

    static DateTime LoadKbLast() { return LoadTime("KbLast"); }

    // 通用：从注册表读一个 ISO 时间串。记录不存在 / 明显异常时退回「本次启动」，
    // 这样首次运行不会显示成「1970 年」那种荒谬的年龄。
    static DateTime LoadTime(string name)
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(StateKey))
            {
                if (k != null)
                {
                    object v = k.GetValue(name);
                    if (v != null)
                    {
                        DateTime t;
                        if (DateTime.TryParse(Convert.ToString(v), out t) &&
                            t <= DateTime.Now.AddMinutes(1) &&      // 时钟回拨/值异常时别信
                            t > DateTime.Now.AddDays(-90))          // 太旧的没参考价值
                            return t;
                    }
                }
            }
        }
        catch { }
        return DateTime.Now;   // 没有记录：以本次启动为基准
    }

    static int LoadInt(string name, int dflt)
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(StateKey))
            {
                if (k != null)
                {
                    object v = k.GetValue(name);
                    if (v != null)
                    {
                        int n;
                        if (int.TryParse(Convert.ToString(v), out n) && n >= 0 && n <= 100) return n;
                    }
                }
            }
        }
        catch { }
        return dflt;
    }

    void SaveKbLast()
    {
        if (NoState) return;   // --capture 截图进程，别动注册表
        if (!kbLastDirty && !msLastDirty) return;
        if ((DateTime.Now - lastKbSave).TotalSeconds < 30) return;
        lastKbSave = DateTime.Now;
        try
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(StateKey))
            {
                if (k == null) return;
                if (kbLastDirty) k.SetValue("KbLast", kbLastOnline.ToString("o"));
                if (msLastDirty)
                {
                    k.SetValue("MsLast", msLastOk.ToString("o"));
                    if (msLastPct >= 0) k.SetValue("MsPct", msLastPct.ToString());
                }
            }
            kbLastDirty = false;
            msLastDirty = false;
        }
        catch { }
    }

    // ---------- 开机自启 ----------
    public bool IsAutoStart()
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                if (k == null) return false;
                object v = k.GetValue(RunName);
                if (v == null) return false;
                string s = v.ToString();
                return s.IndexOf(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }
        catch { return false; }
    }

    public void SetAutoStart(bool on)
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (k == null) return;
                if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"", RegistryValueKind.String);
                else k.DeleteValue(RunName, false);
            }
        }
        catch { }
        AutoStartChecked = IsAutoStart();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { if (msIcon != null) { msIcon.Visible = false; msIcon.Dispose(); } } catch { }
            try { if (kbIcon != null) { kbIcon.Visible = false; kbIcon.Dispose(); } } catch { }
            try { if (pulse != null) pulse.Dispose(); } catch { }
            try { if (traceTick != null) traceTick.Dispose(); } catch { }
            try { if (stats != null) stats.Dispose(); } catch { }
            try { FlushTrace(); } catch { }   // 把内存里最后几行日志落盘
            try { Hist.Flush(); } catch { }   // 把缓冲区里没落盘的历史补上
            try { Stats.Flush(); } catch { }  // 长期统计库同理
            try { if (kbLastDirty || msLastDirty) { lastKbSave = DateTime.MinValue; SaveKbLast(); } } catch { }   // 退出前把最后活跃时间补写一次
        }
        base.Dispose(disposing);
    }
}

// =====================================================================
//  辅助窗口：用于把后台线程的结果切回 UI 线程 + 接收设备变更广播
// =====================================================================
sealed class SyncForm : Form
{
    public SyncForm()
    {
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-32000, -32000);
        Size = new Size(1, 1);
        IntPtr h = Handle; // 必须真正创建句柄，否则 BeginInvoke 不可用
    }
}

sealed class DeviceWatcher : Form
{
    const int WM_DEVICECHANGE = 0x0219;
    public event EventHandler Changed;

    public DeviceWatcher()
    {
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-32000, -32000);
        Size = new Size(1, 1);
        IntPtr h = Handle; // 强制创建句柄，才能收到广播
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_DEVICECHANGE && Changed != null)
        {
            try { Changed(this, EventArgs.Empty); }
            catch { }
        }
        base.WndProc(ref m);
    }
}

// =====================================================================
//  入口
// =====================================================================
static class Program
{
    static string LogPath()
    {
        try { return Store.PathOf("error.log"); }
        catch { return null; }
    }

    static void Log(string where, Exception ex)
    {
        try
        {
            string p = LogPath();
            if (p == null) return;
            File.AppendAllText(p, string.Format("[{0:yyyy-MM-dd HH:mm:ss}] {1}: {2}\r\n{3}\r\n\r\n",
                DateTime.Now, where, ex == null ? "" : ex.Message, ex == null ? "" : ex.ToString()));
        }
        catch { }
    }

    static void OnThreadException(object sender, ThreadExceptionEventArgs e)
    {
        Log("ThreadException", e.Exception); // 记录但继续运行
    }

    static void OnDomainException(object sender, UnhandledExceptionEventArgs e)
    {
        Log("UnhandledException", e.ExceptionObject as Exception);
    }

    static void RenderIconSheet(string outPath)
    {
        int[] pcts = new int[] { 100, 88, 62, 34, 12 };
        int cell = 72, gap = 6;
        int cols = pcts.Length;
        int rows = 8; // 上 4 行 = 32px 原图，下 4 行 = 16px（系统实际显示尺寸）
        using (Bitmap bmp = new Bitmap(cols * (cell + gap) + gap, rows * (cell + gap) + gap))
        {
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(28, 30, 34));
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;

                for (int r = 0; r < rows; r++)
                {
                    int src = r < 4 ? 32 : 16;
                    int rr = r < 4 ? r : r - 4;
                    bool isKb = rr >= 2;
                    bool chg = (rr % 2) == 1;

                    for (int c = 0; c < cols; c++)
                    {
                        using (Bitmap one = new Bitmap(src, src))
                        {
                            using (Graphics g2 = Graphics.FromImage(one))
                            {
                                g2.SmoothingMode = SmoothingMode.AntiAlias;
                                // 前半列用深色背景、后半列用浅色背景，同时检查两种环境下的可见度
                                g2.Clear(c < 2 ? Color.FromArgb(32, 34, 38) : Color.FromArgb(243, 245, 248));
                                IconCache.Draw(g2, isKb, pcts[c], chg, src);
                            }
                            int x = gap + c * (cell + gap);
                            int y = gap + r * (cell + gap);
                            g.DrawImage(one, x, y, cell, cell);
                        }
                    }
                }
            }
            string p = string.IsNullOrEmpty(outPath)
                ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icons.png")
                : outPath;
            bmp.Save(p, System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    [STAThread]
    static void Main(string[] args)
    {
        bool capture = false;
        bool diag = false;
        bool live = false;
        bool icons = false;
        bool stale = false;
        bool offlinePreview = false;
        bool sleepPreview = false;
        bool msIdlePreview = false;
        bool chargePreview = false;
        bool menuPreview = false;
        bool menuShow = false;
        bool statsPreview = false;
        bool statsLive = false;
        bool fake = false;
        bool kbTab = false;
        int probeSec = 0;
        int fakeDays = 0;
        string outPath = null;
        long probeHwnd = 0;
        foreach (string a in args)
        {
            if (a == "--capture") capture = true;
            else if (a == "--diag") diag = true;
            else if (a == "--live") live = true;
            else if (a == "--icons") icons = true;
            else if (a.StartsWith("--out=")) outPath = a.Substring(6);
            else if (a.StartsWith("--fsprobe=")) long.TryParse(a.Substring(10), out probeHwnd);
            else if (a == "--stale") stale = true;
            else if (a == "--offline") offlinePreview = true;
            else if (a == "--sleep") sleepPreview = true;
            else if (a == "--msidle") msIdlePreview = true;
            else if (a == "--charge") chargePreview = true;
            else if (a == "--menu") menuPreview = true;
            else if (a == "--menu-show") menuShow = true;
            else if (a == "--stats") statsPreview = true;
            else if (a == "--stats-show") statsLive = true;
            else if (a == "--fake") fake = true;
            else if (a == "--kb") kbTab = true;
            else if (a == "--help-card") StatsPanel.ShowHelp = true;
            else if (a == "--avg-card") StatsPanel.ShowAvgHelp = true;
            else if (a.StartsWith("--probe=")) int.TryParse(a.Substring(8), out probeSec);
            else if (a.StartsWith("--days=")) int.TryParse(a.Substring(7), out fakeDays);
        }

        if (icons)
        {
            RenderIconSheet(outPath);
            return;
        }

        if (menuShow)
        {
            Application.EnableVisualStyles();
            string p = string.IsNullOrEmpty(outPath)
                ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "menu-live.png")
                : outPath;
            TrayMenu.LiveShot(p);
            Console.WriteLine(p);
            return;
        }

        if (menuPreview)
        {
            // 把浅/深两版菜单离屏渲染成一张对照图，不改任何状态
            Application.EnableVisualStyles();
            string p = string.IsNullOrEmpty(outPath)
                ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "menu-preview.png")
                : outPath;
            TrayMenu.RenderSheet(p);
            Console.WriteLine(p);
            return;
        }

        if (diag || probeHwnd != 0)
        {
            Application.EnableVisualStyles();
            MsInfo ms = Reader.ReadMouse(3);
            KbInfo kb = Reader.ReadKeyboard();
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("mouse ok=" + ms.Ok + " pct=" + ms.Percent + " charging=" + ms.Charging);
            sb.AppendLine("mouse detail: " + Reader.LastMouseError);
            sb.AppendLine("kbd   ok=" + kb.Ok + " pct=" + kb.Percent + " online=" + kb.Online +
                          " driverUp=" + kb.DriverUp + " cacheEmpty=" + kb.CacheEmpty);
            sb.AppendLine("port  " + Reader.PortReady());
            sb.AppendLine("fullscreen " + Reader.FullscreenActive());
            sb.AppendLine("fg " + Reader.DescribeWindow(Native.GetForegroundWindow()));
            if (probeHwnd != 0) sb.AppendLine("probe " + Reader.DescribeWindow(new IntPtr(probeHwnd)));
            Console.WriteLine(sb.ToString());
            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "diag.txt"), sb.ToString(), Encoding.UTF8);
            }
            catch { }
            return;
        }

        if (probeSec > 0)
        {
            // 连续采样鼠标报文，用来分析「鼠标关机后接收器到底回什么」
            StringBuilder psb = new StringBuilder();
            string pf = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "probe.txt");
            DateTime t0 = DateTime.Now;
            while ((DateTime.Now - t0).TotalSeconds < probeSec)
            {
                MsInfo m = Reader.ReadMouse(1);
                psb.AppendLine(string.Format("{0:HH:mm:ss.fff} ok={1} pct={2} present={3} hex=[{5}] chg={6} {4}",
                    DateTime.Now, m.Ok, m.Percent, m.Present, Reader.LastMouseError, Reader.LastMouseHex, Reader.LastChgHex));
                try { File.WriteAllText(pf, psb.ToString(), Encoding.UTF8); } catch { }
                Thread.Sleep(900);
            }
            Console.WriteLine(psb.ToString());
            return;
        }

        bool created;
        Mutex mx = CreateSingleInstanceMutex(out created);
        try
        {
            if (!created && !live && !capture && !statsPreview && !statsLive)
            {
                // 已经有一份在跑：别静默退出（用户会以为程序坏了），
                // 广播一条消息让那份把面板弹出来
                try
                {
                    using (EventWaitHandle ev = EventWaitHandle.OpenExisting(TrayApp.ShowEventName))
                        ev.Set();
                }
                catch { }
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += new ThreadExceptionEventHandler(OnThreadException);
            AppDomain.CurrentDomain.UnhandledException += new UnhandledExceptionEventHandler(OnDomainException);

            // 截图进程只读不写：否则它会把「数据年龄」重置成刚刚，
            // 还会覆盖主进程存下的 MsLast / MsPct
            if (capture || statsPreview || statsLive) TrayApp.NoState = true;

            // 数据搬家只由常驻实例做：截图进程不碰用户的老数据
            if (!capture && !live && !statsPreview && !statsLive) Store.Migrate();

            TrayApp app = new TrayApp();
            TrayApp.TraceOn = true;
            TrayApp.Trace("---- start ----");
            if (stale) app.ForceStale = true;
            if (offlinePreview) app.ForceOffline = true;
            if (sleepPreview) app.ForceSleep = true;
            if (msIdlePreview) app.ForceMsIdle = true;
            if (chargePreview) app.ForceCharging = true;

            if (capture || live || statsPreview || statsLive)
            {
                // 等待首轮读数
                for (int i = 0; i < 200 && app.LastRead == DateTime.MinValue; i++)
                {
                    Application.DoEvents();
                    Thread.Sleep(100);
                }
                // 鼠标可能第一轮读空，等到「有数」或「确认未活跃/断开」再截图，别停在 --
                for (int i = 0; i < 130 && app.MsPercent < 0 && !app.MsIdle && !app.MsOffline && !app.ForceOffline; i++)
                {
                    Application.DoEvents();
                    Thread.Sleep(100);
                }
                Application.DoEvents();

                if (statsLive)
                {
                    // 真实弹出面板 + 统计窗，验证 Owner 层叠、投影、圆角
                    if (fakeDays > 0) StatsPanel.PreviewDays = fakeDays;
                    app.ShowPanelNoAutoHide();
                    app.OpenStats();
                    for (int i = 0; i < 60; i++) { Application.DoEvents(); Thread.Sleep(30); }
                    Rectangle pr = app.PanelBounds;
                    Rectangle sr = app.StatsBounds;
                    if (sr.IsEmpty) sr = pr;
                    Rectangle u = Rectangle.Union(pr, sr);
                    u.Inflate(6, 6);
                    using (Bitmap bmp = new Bitmap(u.Width, u.Height))
                    {
                        using (Graphics g = Graphics.FromImage(bmp))
                            g.CopyFromScreen(u.Left, u.Top, 0, 0, bmp.Size);
                        string p = string.IsNullOrEmpty(outPath)
                            ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "stats-live.png") : outPath;
                        bmp.Save(p, System.Drawing.Imaging.ImageFormat.Png);
                    }
                    app.Dispose();
                    return;
                }

                if (statsPreview)
                {
                    // 没给 --days 就按库里实际跨度来，正好检验默认档位是不是跟数据一致
                    if (fakeDays > 0) StatsPanel.PreviewDays = fakeDays;
                    if (fake) StatsPanel.Fake = StatsPanel.MakeFake("mouse", fakeDays > 0 ? fakeDays : 3);
                    // 浅/深两版并排离屏渲染，用的就是真实 stats.csv
                    StatsPanel sp = new StatsPanel(app);
                    if (kbTab) sp.SetDevice(true);
                    Theme[] th = new Theme[] { Theme.Light(), Theme.DarkT() };
                    string[] lb = new string[] { "浅色", "深色" };
                    int gap = 26;
                    using (Bitmap bmp = new Bitmap(StatsPanel.W * 2 + gap + 48, StatsPanel.H + 72))
                    {
                        using (Graphics g = Graphics.FromImage(bmp))
                        {
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                            using (LinearGradientBrush bgb = new LinearGradientBrush(
                                       new Rectangle(0, 0, bmp.Width, bmp.Height),
                                       Color.FromArgb(58, 62, 70), Color.FromArgb(26, 28, 33), 35f))
                                g.FillRectangle(bgb, 0, 0, bmp.Width, bmp.Height);
                            for (int i = 0; i < 2; i++)
                            {
                                int x = 24 + i * (StatsPanel.W + gap);
                                int y = 44;
                                g.TranslateTransform(x, y);
                                sp.Draw(g, th[i]);
                                g.ResetTransform();
                                using (SolidBrush tb = new SolidBrush(Color.FromArgb(215, 220, 228)))
                                    g.DrawString(lb[i], new Font("Microsoft YaHei UI", 9f), tb, x, y - 26);
                            }
                        }
                        string p = string.IsNullOrEmpty(outPath)
                            ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "stats-preview.png") : outPath;
                        bmp.Save(p, System.Drawing.Imaging.ImageFormat.Png);
                        Console.WriteLine(p);
                    }
                    sp.Dispose();
                    app.Dispose();
                    return;
                }

                if (live)
                {
                    app.ShowPanelNoAutoHide();
                    for (int i = 0; i < 40; i++) { Application.DoEvents(); Thread.Sleep(50); }
                    Rectangle r = app.PanelBounds;
                    using (Bitmap bmp = new Bitmap(r.Width + 8, r.Height + 8))
                    {
                        using (Graphics g = Graphics.FromImage(bmp))
                            g.CopyFromScreen(r.Left - 4, r.Top - 4, 0, 0, bmp.Size);
                        string p = outPath;
                        if (p == null) p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui-live.png");
                        bmp.Save(p, System.Drawing.Imaging.ImageFormat.Png);
                    }
                    app.Dispose();
                    return;
                }

                using (Bitmap bmp = new Bitmap(DetailPanel.W - 16, DetailPanel.H - 16))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.Clear(app.ThemeP > 0.5f ? Color.FromArgb(24, 26, 30) : Color.FromArgb(232, 236, 241));
                        g.TranslateTransform(-8, -8);
                        DetailPanel dp = new DetailPanel(app);
                        dp.Draw(g, Theme.Mix(Theme.Light(), Theme.DarkT(), app.ThemeP));
                    }
                    string p = string.IsNullOrEmpty(outPath)
                        ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui-preview.png") : outPath;
                    bmp.Save(p, System.Drawing.Imaging.ImageFormat.Png);
                }
                app.Dispose();
                return;
            }

            Application.Run(app);
        }
        finally
        {
            // 拿不到全局命名对象时 mx 为 null（禁用了单实例），这里要能容忍
            if (mx != null) { try { mx.Dispose(); } catch { } }
        }
    }

    // 全局命名对象在受限环境（多用户/服务会话）下可能创建失败。
    // 以前失败会直接抛异常且此时异常处理器还没注册 —— 表现为双击后什么都没发生。
    static Mutex CreateSingleInstanceMutex(out bool created)
    {
        created = true;
        try { return new Mutex(true, "Global\\DeviceBatteryTray_Single", out created); }
        catch { }
        try { return new Mutex(true, "Local\\DeviceBatteryTray_Single", out created); }
        catch { }
        created = true;   // 实在不行就不做单实例，至少程序要能起来
        return null;
    }
}
