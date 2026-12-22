using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace PcAgent;

public static class Win32InputService
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseEventMove = 0x0001;
    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventRightDown = 0x0008;
    private const uint MouseEventRightUp = 0x0010;
    private const uint MouseEventMiddleDown = 0x0020;
    private const uint MouseEventMiddleUp = 0x0040;
    private const uint MouseEventWheel = 0x0800;
    private const uint MouseEventHWheel = 0x1000;
    private const uint MouseEventVirtualDesk = 0x4000;
    private const uint MouseEventAbsolute = 0x8000;

    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventUnicode = 0x0004;

    private const ushort VkShift = 0x10;
    private const ushort VkControl = 0x11;
    private const ushort VkMenu = 0x12; // Alt
    private const ushort VkLWin = 0x5B;

    private const ushort VkMediaNextTrack = 0xB0;
    private const ushort VkMediaPrevTrack = 0xB1;
    private const ushort VkMediaStop = 0xB2;
    private const ushort VkMediaPlayPause = 0xB3;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    public static (double VX, double VY) MapWindowNormToVirtualNorm(double normX, double normY, System.Drawing.Rectangle windowRect)
    {
        var vx = GetSystemMetrics(SmXVirtualScreen);
        var vy = GetSystemMetrics(SmYVirtualScreen);
        var vw = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var vh = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        var px = windowRect.Left + Math.Clamp(normX, 0.0, 1.0) * windowRect.Width;
        var py = windowRect.Top + Math.Clamp(normY, 0.0, 1.0) * windowRect.Height;

        return (Math.Clamp((px - vx) / vw, 0.0, 1.0), Math.Clamp((py - vy) / vh, 0.0, 1.0));
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT_WIN32 { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT_WIN32 rcCaret;
    }

    public static bool IsTextInputFocused()
    {
        try
        {
            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                var tid = GetWindowThreadProcessId(fg, out _);
                var gti = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
                if (GetGUIThreadInfo(tid, ref gti))
                {
                    if (gti.hwndCaret != IntPtr.Zero) return true;
                    if (gti.hwndFocus != IntPtr.Zero)
                    {
                        var sb = new StringBuilder(128);
                        GetClassName(gti.hwndFocus, sb, sb.Capacity);
                        var cls = sb.ToString();
                        if (cls.Contains("Edit", StringComparison.OrdinalIgnoreCase) ||
                            cls.Contains("RichEdit", StringComparison.OrdinalIgnoreCase) ||
                            cls.Contains("Scintilla", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }

            var focused = AutomationElement.FocusedElement;
            if (focused is not null)
            {
                var ct = focused.Current.ControlType;
                if (ct == ControlType.Edit) return true;
                if ((ct == ControlType.Document || ct == ControlType.ComboBox) &&
                    focused.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) &&
                    vpObj is ValuePattern vp && !vp.Current.IsReadOnly)
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore cross-process UIA timeouts
        }
        return false;
    }

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int X, int Y);

    public static void HandleMouse(int dx, int dy, double? normX, double? normY, string? btn, string act, int sx, int sy)
    {
        if (normX.HasValue && normY.HasValue)
        {
            var vx = GetSystemMetrics(SmXVirtualScreen);
            var vy = GetSystemMetrics(SmYVirtualScreen);
            var vw = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
            var vh = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));
            var px = (int)Math.Round(vx + Math.Clamp(normX.Value, 0.0, 1.0) * vw);
            var py = (int)Math.Round(vy + Math.Clamp(normY.Value, 0.0, 1.0) * vh);
            SetCursorPos(px, py);

            var ax = (int)Math.Clamp(normX.Value * 65535.0, 0, 65535);
            var ay = (int)Math.Clamp(normY.Value * 65535.0, 0, 65535);
            var moveInput = new[] { MakeMouseInput(ax, ay, 0, MouseEventMove | MouseEventAbsolute | MouseEventVirtualDesk) };
            SendInput(1, moveInput, Marshal.SizeOf<INPUT>());

            if (btn is not null && act is "click" or "double")
            {
                Thread.Sleep(12);
            }
        }
        else if (dx != 0 || dy != 0)
        {
            var moveInput = new[] { MakeMouseInput(dx, dy, 0, MouseEventMove) };
            SendInput(1, moveInput, Marshal.SizeOf<INPUT>());
        }

        if (sy != 0 || sx != 0)
        {
            var wheelInputs = new List<INPUT>(2);
            if (sy != 0) wheelInputs.Add(MakeMouseInput(0, 0, (uint)sy, MouseEventWheel));
            if (sx != 0) wheelInputs.Add(MakeMouseInput(0, 0, (uint)sx, MouseEventHWheel));
            SendInput((uint)wheelInputs.Count, wheelInputs.ToArray(), Marshal.SizeOf<INPUT>());
        }

        var (downFlag, upFlag) = btn switch
        {
            "left" => (MouseEventLeftDown, MouseEventLeftUp),
            "right" => (MouseEventRightDown, MouseEventRightUp),
            "middle" => (MouseEventMiddleDown, MouseEventMiddleUp),
            _ => (0u, 0u)
        };

        if (downFlag == 0) return;

        switch (act)
        {
            case "down":
            {
                var arr = new[] { MakeMouseInput(0, 0, 0, downFlag) };
                SendInput(1, arr, Marshal.SizeOf<INPUT>());
                break;
            }
            case "up":
            {
                var arr = new[] { MakeMouseInput(0, 0, 0, upFlag) };
                SendInput(1, arr, Marshal.SizeOf<INPUT>());
                break;
            }
            case "click":
            {
                var down = new[] { MakeMouseInput(0, 0, 0, downFlag) };
                SendInput(1, down, Marshal.SizeOf<INPUT>());
                Thread.Sleep(20);
                var up = new[] { MakeMouseInput(0, 0, 0, upFlag) };
                SendInput(1, up, Marshal.SizeOf<INPUT>());
                break;
            }
            case "double":
            {
                for (var i = 0; i < 2; i++)
                {
                    var down = new[] { MakeMouseInput(0, 0, 0, downFlag) };
                    SendInput(1, down, Marshal.SizeOf<INPUT>());
                    Thread.Sleep(15);
                    var up = new[] { MakeMouseInput(0, 0, 0, upFlag) };
                    SendInput(1, up, Marshal.SizeOf<INPUT>());
                    if (i == 0) Thread.Sleep(35);
                }
                break;
            }
        }
    }

    public static void HandleTextReplace(int backspaces, string? text)
    {
        var inputs = new List<INPUT>(Math.Max(0, backspaces) * 2 + (text?.Length ?? 0) * 2);
        for (var i = 0; i < backspaces; i++)
        {
            inputs.Add(MakeKeyInput(0x08, 0, 0));
            inputs.Add(MakeKeyInput(0x08, 0, KeyEventKeyUp));
        }

        if (!string.IsNullOrEmpty(text))
        {
            foreach (var ch in text)
            {
                inputs.Add(MakeKeyInput(0, ch, KeyEventUnicode));
                inputs.Add(MakeKeyInput(0, ch, KeyEventUnicode | KeyEventKeyUp));
            }
        }

        if (inputs.Count > 0)
        {
            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
        }
    }

    public static void HandleKey(ushort vk, bool ctrl, bool alt, bool shift, bool win, string act, string? text)
    {
        if (!string.IsNullOrEmpty(text))
        {
            SendUnicodeText(text);
            return;
        }

        if (vk == 0) return;

        var inputs = new List<INPUT>(10);
        if (act is "press" or "down")
        {
            if (ctrl) inputs.Add(MakeKeyInput(VkControl, 0, 0));
            if (alt) inputs.Add(MakeKeyInput(VkMenu, 0, 0));
            if (shift) inputs.Add(MakeKeyInput(VkShift, 0, 0));
            if (win) inputs.Add(MakeKeyInput(VkLWin, 0, 0));

            inputs.Add(MakeKeyInput(vk, 0, 0));
        }

        if (act is "press" or "up")
        {
            inputs.Add(MakeKeyInput(vk, 0, KeyEventKeyUp));
            if (win) inputs.Add(MakeKeyInput(VkLWin, 0, KeyEventKeyUp));
            if (shift) inputs.Add(MakeKeyInput(VkShift, 0, KeyEventKeyUp));
            if (alt) inputs.Add(MakeKeyInput(VkMenu, 0, KeyEventKeyUp));
            if (ctrl) inputs.Add(MakeKeyInput(VkControl, 0, KeyEventKeyUp));
        }

        if (inputs.Count > 0)
        {
            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
        }
    }

    public static void SendMediaKey(string cmd)
    {
        ushort vk = cmd switch
        {
            "play_pause" => VkMediaPlayPause,
            "next" => VkMediaNextTrack,
            "prev" => VkMediaPrevTrack,
            "stop" => VkMediaStop,
            _ => 0
        };
        if (vk != 0)
        {
            HandleKey(vk, false, false, false, false, "press", null);
        }
    }

    private static void SendUnicodeText(string text)
    {
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (var ch in text)
        {
            inputs.Add(MakeKeyInput(0, ch, KeyEventUnicode));
            inputs.Add(MakeKeyInput(0, ch, KeyEventUnicode | KeyEventKeyUp));
        }

        if (inputs.Count > 0)
        {
            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
        }
    }

    private static INPUT MakeMouseInput(int dx, int dy, uint data, uint flags) => new()
    {
        Type = InputMouse,
        U = new INPUTUNION
        {
            mi = new MOUSEINPUT
            {
                dx = dx,
                dy = dy,
                mouseData = data,
                dwFlags = flags,
                time = 0,
                dwExtraInfo = IntPtr.Zero
            }
        }
    };

    private static INPUT MakeKeyInput(ushort vk, ushort scan, uint flags) => new()
    {
        Type = InputKeyboard,
        U = new INPUTUNION
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = scan,
                dwFlags = flags,
                time = 0,
                dwExtraInfo = IntPtr.Zero
            }
        }
    };

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [MarshalAs(UnmanagedType.LPArray), In] INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public INPUTUNION U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }
}
