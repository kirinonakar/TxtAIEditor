using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace TxtAIEditor.Controls
{
    internal static class AgentWindowsBackgroundInput
    {
        public static Process? LaunchApplication(string target, string arguments)
        {
            var info = new ShellExecuteInfo
            {
                Size = (uint)Marshal.SizeOf<ShellExecuteInfo>(),
                Mask = 0x00000040 | 0x00000100 | 0x00000400, // NOCLOSEPROCESS, NOASYNC, FLAG_NO_UI
                File = target,
                Parameters = arguments,
                Show = 4 // SW_SHOWNOACTIVATE. The launched app may choose to activate itself.
            };
            if (!ShellExecuteEx(ref info))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            if (info.Process == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                uint id = GetProcessId(info.Process);
                return id == 0 ? null : Process.GetProcessById((int)id);
            }
            catch (ArgumentException)
            {
                return null; // A launcher may exit after forwarding the request.
            }
            finally
            {
                CloseHandle(info.Process);
            }
        }

        public static void Click(IntPtr window, int screenX, int screenY, string button, int count)
        {
            IntPtr target = FindClientWindow(window, screenX, screenY, out Point point);
            (uint down, int flag) = button switch
            {
                "left" => (0x0201u, 0x0001),
                "right" => (0x0204u, 0x0002),
                "middle" => (0x0207u, 0x0010),
                _ => throw new ArgumentOutOfRangeException(nameof(button))
            };
            nint coordinates = PackPoint(point);
            bool handlesDoubleClick = (GetClassLongPtr(target, -26).ToInt64() & 0x0008) != 0; // GCL_STYLE, CS_DBLCLKS
            for (int index = 0; index < count; index++)
            {
                Post(window, target, index == 1 && handlesDoubleClick ? down + 2 : down, flag, coordinates);
                Post(window, target, down + 1, 0, coordinates);
            }
        }

        public static void Scroll(IntPtr window, int screenX, int screenY, int deltaX, int deltaY)
        {
            IntPtr target = FindClientWindow(window, screenX, screenY, out _);
            nint coordinates = PackPoint(new Point { X = screenX, Y = screenY });
            if (deltaX is < short.MinValue or > short.MaxValue || deltaY is < short.MinValue or > short.MaxValue)
            {
                throw new InvalidOperationException("Background wheel deltas must fit in a signed 16-bit integer.");
            }

            if (deltaY != 0)
            {
                Post(window, target, 0x020A, unchecked((int)((uint)(ushort)deltaY << 16)), coordinates); // WM_MOUSEWHEEL
            }

            if (deltaX != 0)
            {
                Post(window, target, 0x020E, unchecked((int)((uint)(ushort)deltaX << 16)), coordinates); // WM_MOUSEHWHEEL
            }
        }

        public static void TypeText(IntPtr window, IntPtr target, string text, bool replace, bool pressEnter)
        {
            EnsureTarget(window, target);
            var className = new StringBuilder(64);
            if (GetClassName(target, className, className.Capacity) == 0 ||
                !className.ToString().Equals("Edit", StringComparison.OrdinalIgnoreCase) ||
                (GetWindowLong(target, -16) & 0x0800) != 0) // GWL_STYLE, ES_READONLY
            {
                throw new InvalidOperationException("This text target needs a writable UIA ValuePattern or a native Win32 Edit control for background input. Use a current ref with replace=true and pressEnter=false for ValuePattern.");
            }

            if (text.Contains('\0'))
            {
                throw new InvalidOperationException("A native Edit control cannot accept text containing a null character.");
            }

            if (replace)
            {
                SendEditMessage(window, target, 0x00B1, 0, -1); // EM_SETSEL: select all
            }

            if (text.Length > 0 || replace)
            {
                IntPtr value = Marshal.StringToHGlobalUni(text.ReplaceLineEndings("\r\n"));
                try
                {
                    SendEditMessage(window, target, 0x00C2, 1, value); // EM_REPLACESEL: replace selection or insert at caret, with undo
                }
                finally
                {
                    Marshal.FreeHGlobal(value);
                }
            }

            if (pressEnter)
            {
                PostKey(window, target, 0x0D);
            }
        }

        public static void PressKey(IntPtr window, ushort key)
        {
            PostKey(window, GetFocusedControl(window), key);
        }

        public static IntPtr GetFocusedControl(IntPtr window)
        {
            uint threadId = GetWindowThreadProcessId(window, out _);
            var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
            if (threadId == 0 || !GetGUIThreadInfo(threadId, ref info) || !IsTarget(window, info.Focus))
            {
                throw new InvalidOperationException("The selected window has no identifiable focused control. Use an accessibility ref where supported.");
            }

            return info.Focus;
        }

        private static void PostKey(IntPtr window, IntPtr target, ushort key)
        {
            if (key > byte.MaxValue)
            {
                throw new InvalidOperationException("Use type_text to enter characters without a Windows virtual key.");
            }

            uint scanCode = MapVirtualKey(key, 4); // MAPVK_VK_TO_VSC_EX
            int keyData = 1 | ((int)(scanCode & 0xFF) << 16);
            if ((scanCode & 0xFF00) == 0xE000)
            {
                keyData |= 1 << 24;
            }

            Post(window, target, 0x0100, key, keyData); // WM_KEYDOWN
            Post(window, target, 0x0101, key, keyData | unchecked((int)0xC0000000)); // WM_KEYUP
        }

        private static IntPtr FindClientWindow(IntPtr window, int screenX, int screenY, out Point point)
        {
            if (IsIconic(window))
            {
                throw new InvalidOperationException("A minimized window has no client coordinates for background input. Use a UIA ref with a supported pattern.");
            }

            IntPtr target = window;
            while (true)
            {
                EnsureTarget(window, target);
                point = new Point { X = screenX, Y = screenY };
                if (!ScreenToClient(target, ref point) || !GetClientRect(target, out Rect client) ||
                    point.X < 0 || point.Y < 0 || point.X >= client.Right || point.Y >= client.Bottom)
                {
                    throw new InvalidOperationException("The point is outside the selected window's client area. Use a UIA ref for window chrome.");
                }

                // Search within the selected HWND, independent of desktop occlusion.
                IntPtr child = ChildWindowFromPointEx(target, point, 0x0001 | 0x0004); // Skip invisible and transparent children.
                if (child == target || child == IntPtr.Zero)
                {
                    return target;
                }

                target = child;
            }
        }

        private static bool IsTarget(IntPtr window, IntPtr target) => target != IntPtr.Zero &&
            (target == window || IsChild(window, target)) && IsWindowVisible(target) && IsWindowEnabled(target);

        private static void EnsureTarget(IntPtr window, IntPtr target)
        {
            if (!IsTarget(window, target))
            {
                throw new InvalidOperationException("No enabled native control in the selected window can receive this background input.");
            }
        }

        private static nint PackPoint(Point point)
        {
            if (point.X is < short.MinValue or > short.MaxValue || point.Y is < short.MinValue or > short.MaxValue)
            {
                throw new InvalidOperationException("The background input coordinates are out of Win32 message range.");
            }

            return unchecked((int)((uint)(ushort)point.Y << 16 | (ushort)point.X));
        }

        private static void Post(IntPtr window, IntPtr target, uint message, nint wParam, nint lParam)
        {
            EnsureTarget(window, target);
            if (!PostMessage(target, message, wParam, lParam))
            {
                throw new InvalidOperationException("Windows rejected a background input message. Inspect the window before retrying; earlier messages may have been delivered.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            }
        }

        private static void SendEditMessage(IntPtr window, IntPtr target, uint message, nint wParam, nint lParam)
        {
            EnsureTarget(window, target);
            const uint flags = 0x0001 | 0x0002 | 0x0020; // BLOCK, ABORTIFHUNG, ERRORONEXIT
            if (SendMessageTimeout(target, message, wParam, lParam, flags, 500, out _) == IntPtr.Zero)
            {
                throw new InvalidOperationException("The background Edit control did not acknowledge the message. Inspect the control before retrying.");
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Point { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            public uint Size, Flags;
            public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
            public Rect CaretRect;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShellExecuteInfo
        {
            public uint Size, Mask;
            public IntPtr Window;
            public string? Verb, File, Parameters, Directory;
            public int Show;
            public IntPtr Instance, IdList;
            public string? Class;
            public IntPtr ClassKey;
            public uint Hotkey;
            public IntPtr IconOrMonitor, Process;
        }

        [DllImport("shell32.dll", EntryPoint = "ShellExecuteExW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool ShellExecuteEx(ref ShellExecuteInfo info);

        [DllImport("kernel32.dll")]
        private static extern uint GetProcessId(IntPtr process);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr window, uint message, nint wParam, nint lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);

        [DllImport("user32.dll")]
        private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool IsChild(IntPtr parent, IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr window, ref Point point);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr window, out Rect rect);

        [DllImport("user32.dll")]
        private static extern IntPtr ChildWindowFromPointEx(IntPtr window, Point point, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder className, int capacity);

        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
        private static extern IntPtr GetClassLongPtr(IntPtr window, int index);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr window, int index);

        [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
        private static extern uint MapVirtualKey(uint code, uint mapType);
    }
}
