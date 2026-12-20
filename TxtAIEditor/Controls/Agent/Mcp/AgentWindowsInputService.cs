using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentWindowsInputService
    {
        private const uint InputKeyboard = 1;
        private const uint InputMouse = 0;
        private const uint KeyEventKeyUp = 0x0002;
        private const uint KeyEventUnicode = 0x0004;
        private const uint MouseEventMove = 0x0001;
        private const uint MouseEventLeftDown = 0x0002;
        private const uint MouseEventLeftUp = 0x0004;
        private const uint MouseEventRightDown = 0x0008;
        private const uint MouseEventRightUp = 0x0010;
        private const uint MouseEventMiddleDown = 0x0020;
        private const uint MouseEventMiddleUp = 0x0040;
        private const uint MouseEventWheel = 0x0800;
        private const uint MouseEventMoveNoCoalesce = 0x2000;
        private const uint MouseEventVirtualDesk = 0x4000;
        private const uint MouseEventAbsolute = 0x8000;
        private const uint CfUnicodeText = 13;

        public void FocusWindow(IntPtr window)
        {
            if (IsIconic(window))
            {
                ShowWindow(window, 9);
            }

            IntPtr foreground = GetForegroundWindow();
            if (foreground == window)
            {
                return;
            }

            uint currentThread = GetCurrentThreadId();
            uint targetThread = GetWindowThreadProcessId(window, out _);
            uint foregroundThread = foreground == IntPtr.Zero
                ? 0
                : GetWindowThreadProcessId(foreground, out _);
            bool attachedTarget = targetThread != 0 &&
                targetThread != currentThread &&
                AttachThreadInput(currentThread, targetThread, true);
            bool attachedForeground = foregroundThread != 0 &&
                foregroundThread != currentThread &&
                foregroundThread != targetThread &&
                AttachThreadInput(currentThread, foregroundThread, true);
            try
            {
                BringWindowToTop(window);
                SetForegroundWindow(window);
                SetActiveWindow(window);
                SetFocus(window);
            }
            finally
            {
                if (attachedForeground)
                {
                    AttachThreadInput(currentThread, foregroundThread, false);
                }

                if (attachedTarget)
                {
                    AttachThreadInput(currentThread, targetThread, false);
                }
            }

            Thread.Sleep(50);
            if (GetForegroundWindow() != window)
            {
                SetForegroundWindow(window);
                Thread.Sleep(50);
            }

            if (GetForegroundWindow() != window)
            {
                throw new InvalidOperationException("Windows did not activate the target window. Input was cancelled to avoid controlling another application.");
            }
        }

        public void SetCursorPosition(int screenX, int screenY)
        {
            if (!SetCursorPos(screenX, screenY))
            {
                throw new InvalidOperationException($"Windows could not move the mouse cursor to ({screenX}, {screenY}).");
            }
        }

        public void VerifyCursorPosition(int screenX, int screenY)
        {
            if (!GetCursorPos(out Point cursor) || Math.Abs(cursor.X - screenX) > 1 || Math.Abs(cursor.Y - screenY) > 1)
            {
                throw new InvalidOperationException($"Mouse cursor coordinate verification failed. requested=({screenX}, {screenY}), actual=({cursor.X}, {cursor.Y}).");
            }
        }

        public static bool IsPointerOverWindow(IntPtr window, int screenX, int screenY)
        {
            IntPtr hit = WindowFromPoint(new Point { X = screenX, Y = screenY });
            return hit != IntPtr.Zero && (hit == window || IsChild(window, hit));
        }

        public void VerifyForegroundPointerTarget(IntPtr window, int screenX, int screenY)
        {
            if (GetForegroundWindow() != window)
            {
                throw new InvalidOperationException("The target window lost foreground focus. Pointer input stopped. Inspect the window before retrying.");
            }

            if (!IsPointerOverWindow(window, screenX, screenY))
            {
                throw new InvalidOperationException($"Screen point ({screenX}, {screenY}) does not hit the target window. Choose an exposed part of the window and capture it again.");
            }
        }

        public async Task DragAsync(IntPtr window, IReadOnlyList<(int X, int Y)[]> strokes, string button, CancellationToken cancellationToken)
        {
            var desktop = (Left: GetSystemMetrics(76), Top: GetSystemMetrics(77),
                Width: GetSystemMetrics(78), Height: GetSystemMetrics(79));
            if (desktop.Width <= 0 || desktop.Height <= 0)
            {
                throw new InvalidOperationException("Cannot read the virtual desktop bounds for pointer input.");
            }

            foreach (var stroke in strokes)
            {
                foreach (var point in stroke)
                {
                    VerifyForegroundPointerTarget(window, point.X, point.Y);
                }
            }

            foreach (var stroke in strokes)
            {
                await SendStrokeAsync(window, stroke, desktop, button, cancellationToken);
            }
        }

        private async Task SendStrokeAsync(IntPtr window, (int X, int Y)[] path,
            (int Left, int Top, int Width, int Height) desktop, string button, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var previous = path[0];
            VerifyForegroundPointerTarget(window, previous.X, previous.Y);
            MovePointer(previous, desktop);
            await Task.Delay(75, cancellationToken);
            VerifyForegroundPointerTarget(window, previous.X, previous.Y);
            VerifyCursorPosition(previous.X, previous.Y);

            SendMouseDown(button);
            try
            {
                await Task.Delay(50, cancellationToken);
                for (int index = 1; index < path.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var point = path[index];
                    VerifyCursorPosition(previous.X, previous.Y);
                    VerifyForegroundPointerTarget(window, point.X, point.Y);
                    MovePointer(point, desktop);
                    previous = point;
                    await Task.Delay(15, cancellationToken);
                }

                VerifyForegroundPointerTarget(window, previous.X, previous.Y);
                VerifyCursorPosition(previous.X, previous.Y);
            }
            finally
            {
                SendMouseUp(button);
            }
        }

        private static void MovePointer((int X, int Y) point, (int Left, int Top, int Width, int Height) desktop)
        {
            // Keep pointer movement and button transitions in the same input stream.
            Input move = CreateMouseInput(MouseEventMove | MouseEventMoveNoCoalesce | MouseEventVirtualDesk | MouseEventAbsolute, 0);
            move.Union.Mouse.X = NormalizeMouseCoordinate(point.X, desktop.Left, desktop.Width);
            move.Union.Mouse.Y = NormalizeMouseCoordinate(point.Y, desktop.Top, desktop.Height);
            SendInputs(new[] { move });
        }

        private static int NormalizeMouseCoordinate(int pixel, int origin, int extent)
        {
            long offset = (long)pixel - origin;
            if (offset < 0 || offset >= extent)
            {
                throw new InvalidOperationException("The pointer point is outside the virtual desktop.");
            }

            // Use the center of the physical pixel in the 16-bit input range.
            return (int)(((offset * 2 + 1) * 65536) / (2L * extent));
        }

        public void PositionCursor(int screenX, int screenY)
        {
            SetCursorPos(screenX, screenY);
        }

        public bool TryMapKey(string key, out ushort virtualKey)
        {
            if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]))
            {
                virtualKey = char.ToUpperInvariant(key[0]);
                return true;
            }

            virtualKey = key.ToLowerInvariant() switch
            {
                "enter" => 0x0D,
                "escape" or "esc" => 0x1B,
                "tab" => 0x09,
                "space" => 0x20,
                "backspace" => 0x08,
                "delete" => 0x2E,
                "home" => 0x24,
                "end" => 0x23,
                "pageup" => 0x21,
                "pagedown" => 0x22,
                "up" => 0x26,
                "down" => 0x28,
                "left" => 0x25,
                "right" => 0x27,
                "f5" => 0x74,
                "f6" => 0x75,
                "f11" => 0x7A,
                "f12" => 0x7B,
                "`" or "backtick" or "grave" => 0xC0,
                _ => 0
            };
            return virtualKey != 0;
        }

        public void SendUnicodeText(string text)
        {
            foreach (char character in text)
            {
                if (character == '\r')
                {
                    continue;
                }

                if (character == '\n')
                {
                    SendVirtualKey(0x0D);
                    continue;
                }

                if (character == '\t')
                {
                    SendVirtualKey(0x09);
                    continue;
                }

                SendInputs(new[]
                {
                    CreateKeyboardInput(0, character, KeyEventUnicode),
                    CreateKeyboardInput(0, character, KeyEventUnicode | KeyEventKeyUp)
                });
            }
        }

        public void SendShortcut(ushort modifier, ushort key)
        {
            SendVirtualKeyDown(modifier);
            SendVirtualKey(key);
            SendVirtualKeyUp(modifier);
        }

        public static bool RequiresShortcutApproval(ushort key, bool ctrl, bool alt, bool shift, bool win, bool browser)
        {
            // Windows launchers, registered shortcuts and integrated terminals.
            return win || (ctrl && alt) || (alt && key is 0x20 or 0x7B) ||
                (ctrl && key is 0x1B or 0xC0) ||
                (!browser && ctrl && shift && key is 'T' or 'P' or 'C' or 'N');
        }

        public void SendKeyWithModifiers(ushort key, bool ctrl, bool alt, bool shift, bool win = false)
        {
            var inputs = new List<Input>(10);
            if (win) inputs.Add(CreateKeyboardInput(0x5B, 0, 1)); // Extended left Windows key
            if (ctrl) inputs.Add(CreateKeyboardInput(0x11, 0, 0));
            if (alt) inputs.Add(CreateKeyboardInput(0x12, 0, 0));
            if (shift) inputs.Add(CreateKeyboardInput(0x10, 0, 0));
            inputs.Add(CreateKeyboardInput(key, 0, 0));
            for (int i = inputs.Count - 1; i >= 0; i--)
            {
                var keyboard = inputs[i].Union.Keyboard;
                inputs.Add(CreateKeyboardInput(keyboard.VirtualKey, 0, keyboard.Flags | KeyEventKeyUp));
            }
            SendInputs(inputs.ToArray());
        }

        public void SendVirtualKey(ushort key)
        {
            SendInputs(new[] { CreateKeyboardInput(key, 0, 0), CreateKeyboardInput(key, 0, KeyEventKeyUp) });
        }

        public void SendVirtualKeyDown(ushort key)
        {
            SendInputs(new[] { CreateKeyboardInput(key, 0, 0) });
        }

        public void SendVirtualKeyUp(ushort key)
        {
            SendInputs(new[] { CreateKeyboardInput(key, 0, KeyEventKeyUp) });
        }

        public void SendMouseClick(string button)
        {
            (uint down, uint up) = button switch
            {
                "left" => (MouseEventLeftDown, MouseEventLeftUp),
                "right" => (MouseEventRightDown, MouseEventRightUp),
                "middle" => (MouseEventMiddleDown, MouseEventMiddleUp),
                _ => throw new InvalidOperationException($"Unsupported mouse button: {button}")
            };
            SendInputs(new[] { CreateMouseInput(down, 0) });
            Thread.Sleep(25);
            SendInputs(new[] { CreateMouseInput(up, 0) });
        }

        private void SendMouseDown(string button)
        {
            uint down = button switch
            {
                "left" => MouseEventLeftDown,
                "right" => MouseEventRightDown,
                "middle" => MouseEventMiddleDown,
                _ => throw new InvalidOperationException($"Unsupported mouse button: {button}")
            };
            SendInputs(new[] { CreateMouseInput(down, 0) });
        }

        private void SendMouseUp(string button)
        {
            uint up = button switch
            {
                "left" => MouseEventLeftUp,
                "right" => MouseEventRightUp,
                "middle" => MouseEventMiddleUp,
                _ => throw new InvalidOperationException($"Unsupported mouse button: {button}")
            };
            SendInputs(new[] { CreateMouseInput(up, 0) });
        }

        public void SendMouseWheel(int delta)
        {
            SendInputs(new[] { CreateMouseInput(MouseEventWheel, unchecked((uint)delta)) });
        }

        public uint GetClipboardSequence()
        {
            return GetClipboardSequenceNumber();
        }

        public bool TryReadClipboardText(out string text)
        {
            text = string.Empty;
            if (!OpenClipboard(IntPtr.Zero))
            {
                return false;
            }

            try
            {
                IntPtr handle = GetClipboardData(CfUnicodeText);
                if (handle == IntPtr.Zero)
                {
                    return false;
                }

                IntPtr pointer = GlobalLock(handle);
                if (pointer == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    text = Marshal.PtrToStringUni(pointer) ?? string.Empty;
                    return true;
                }
                finally
                {
                    GlobalUnlock(handle);
                }
            }
            finally
            {
                CloseClipboard();
            }
        }

        private static Input CreateKeyboardInput(ushort virtualKey, ushort scanCode, uint flags)
        {
            return new Input
            {
                Type = InputKeyboard,
                Union = new InputUnion
                {
                    Keyboard = new KeyboardInput
                    {
                        VirtualKey = virtualKey,
                        ScanCode = scanCode,
                        Flags = flags
                    }
                }
            };
        }

        private static Input CreateMouseInput(uint flags, uint data)
        {
            return new Input
            {
                Type = InputMouse,
                Union = new InputUnion
                {
                    Mouse = new MouseInput
                    {
                        MouseData = data,
                        Flags = flags
                    }
                }
            };
        }

        private static void SendInputs(Input[] inputs)
        {
            if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            {
                throw new InvalidOperationException("Windows rejected browser input automation.");
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Point
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint Type;
            public InputUnion Union;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MouseInput Mouse;
            [FieldOffset(0)] public KeyboardInput Keyboard;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int X;
            public int Y;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public UIntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeyboardInput
        {
            public ushort VirtualKey;
            public ushort ScanCode;
            public uint Flags;
            public uint Time;
            public UIntPtr ExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint inputCount, Input[] inputs, int inputSize);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr SetActiveWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr SetFocus(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint attachThread, uint attachToThread, bool attach);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Point point);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(Point point);

        [DllImport("user32.dll")]
        private static extern bool IsChild(IntPtr parent, IntPtr window);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll")]
        private static extern bool OpenClipboard(IntPtr newOwner);

        [DllImport("user32.dll")]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll")]
        private static extern IntPtr GetClipboardData(uint format);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalLock(IntPtr memory);

        [DllImport("kernel32.dll")]
        private static extern bool GlobalUnlock(IntPtr memory);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();
    }
}
