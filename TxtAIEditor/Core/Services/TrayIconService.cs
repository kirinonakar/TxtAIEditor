using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace TxtAIEditor.Core.Services
{
    internal sealed class TrayIconService : IDisposable
    {
        private const uint TrayIconId = 1;
        private const uint TrayCallbackMessage = 0x8000 + 42;
        private const uint ShowTrayMenuMessage = 0x8000 + 43;
        private const uint NifMessage = 0x00000001;
        private const uint NifIcon = 0x00000002;
        private const uint NifTip = 0x00000004;
        private const uint NifShowTip = 0x00000080;
        private const uint NimAdd = 0x00000000;
        private const uint NimDelete = 0x00000002;
        private const uint NimSetVersion = 0x00000004;
        private const uint NotifyIconVersion4 = 4;
        private const uint ImageIcon = 1;
        private const uint LoadFromFile = 0x00000010;
        private const uint LoadDefaultSize = 0x00000040;
        private const uint WsPopup = 0x80000000;
        private const uint WsExToolWindow = 0x00000080;
        private const uint WmContextMenu = 0x007B;
        private const uint WmInitMenuPopup = 0x0117;
        private const uint WmLButtonDoubleClick = 0x0203;
        private const uint WmRButtonUp = 0x0205;
        private const uint NinKeySelect = 0x0401;
        private const uint WmNull = 0x0000;
        private const uint MfString = 0x00000000;
        private const uint MfGrayed = 0x00000001;
        private const uint MfPopup = 0x00000010;
        private const uint MfSeparator = 0x00000800;
        private const uint TpmRightButton = 0x0002;
        private const uint TpmReturnCommand = 0x0100;
        private const uint OpenMenuCommand = 1;
        private const uint CloseMenuCommand = 2;
        private const uint AddNoteCommand = 3;
        private const uint OpenAllNotesCommand = 4;
        private const uint WindowMenuCommandBase = 100;
        private const uint LastMenuCommand = ushort.MaxValue - 1;
        private const nuint SubclassId = 0x54524159;

        private readonly IntPtr _dpiWindowHandle;
        private readonly IntPtr _trayWindowHandle;
        private readonly string _toolTip;
        private readonly string _openText;
        private readonly string _closeText;
        private readonly Func<IReadOnlyList<TrayWindowItem>> _getWindows;
        private readonly Action _openRequested;
        private readonly Action _closeRequested;
        private readonly TrayQuickNotesMenu _quickNotes;
        private readonly SubclassProc _subclassProc;
        private readonly uint _taskbarCreatedMessage;
        private IntPtr _iconHandle;
        private IntPtr _notesSubmenu;
        private Action? _populateNotesSubmenu;
        private TrayQuickNoteRows? _noteRows;
        private bool _usesVersion4;
        private Point? _pendingMenuPosition;
        private bool _showingMenu;
        private bool _disposed;

        public TrayIconService(
            IntPtr windowHandle,
            string toolTip,
            string openText,
            string closeText,
            Func<IReadOnlyList<TrayWindowItem>> getWindows,
            Action openRequested,
            Action closeRequested,
            TrayQuickNotesMenu quickNotes)
        {
            _dpiWindowHandle = windowHandle;
            _toolTip = toolTip;
            _openText = openText;
            _closeText = closeText;
            _getWindows = getWindows;
            _openRequested = openRequested;
            _closeRequested = closeRequested;
            _quickNotes = quickNotes;
            _subclassProc = WindowSubclassProc;
            _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

            // Give the tray menu its own foreground window without raising an editor window.
            _trayWindowHandle = CreateWindowEx(
                WsExToolWindow, "Static", null, WsPopup, 0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_trayWindowHandle == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            try
            {
                if (!SetWindowSubclass(_trayWindowHandle, _subclassProc, SubclassId, 0))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                _iconHandle = LoadTrayIcon();
                AddTrayIcon();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            NotifyIconData data = CreateNotifyIconData();
            ShellNotifyIcon(NimDelete, ref data);
            RemoveWindowSubclass(_trayWindowHandle, _subclassProc, SubclassId);
            DestroyWindow(_trayWindowHandle);

            if (_iconHandle != IntPtr.Zero)
            {
                DestroyIcon(_iconHandle);
                _iconHandle = IntPtr.Zero;
            }
        }

        private void AddTrayIcon()
        {
            NotifyIconData data = CreateNotifyIconData();
            if (!ShellNotifyIcon(NimAdd, ref data))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            data.TimeoutOrVersion = NotifyIconVersion4;
            _usesVersion4 = ShellNotifyIcon(NimSetVersion, ref data);
        }

        private NotifyIconData CreateNotifyIconData()
        {
            return new NotifyIconData
            {
                Size = (uint)Marshal.SizeOf<NotifyIconData>(),
                WindowHandle = _trayWindowHandle,
                Id = TrayIconId,
                Flags = NifMessage | NifIcon | NifTip | NifShowTip,
                CallbackMessage = TrayCallbackMessage,
                IconHandle = _iconHandle,
                Tip = _toolTip
            };
        }

        private static IntPtr LoadTrayIcon()
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "TxtAIEditor.ico");
            IntPtr iconHandle = LoadImage(IntPtr.Zero, iconPath, ImageIcon, 0, 0, LoadFromFile | LoadDefaultSize);
            if (iconHandle == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            return iconHandle;
        }

        private IntPtr WindowSubclassProc(
            IntPtr windowHandle,
            uint message,
            IntPtr wParam,
            IntPtr lParam,
            nuint subclassId,
            nuint referenceData)
        {
            if (message == WmInitMenuPopup && wParam == _notesSubmenu && _populateNotesSubmenu is Action populate)
            {
                _populateNotesSubmenu = null;
                try
                {
                    populate();
                }
                catch (Exception ex) when (AppErrorHandler.IsRecoverable(ex))
                {
                    Debug.WriteLine($"Failed to populate quick note menu: {ex.Message}");
                }
                return IntPtr.Zero;
            }

            if (_noteRows?.HandleMenuMessage(message, wParam, lParam) == true)
            {
                return new IntPtr(1);
            }

            if (message == _taskbarCreatedMessage && !_disposed)
            {
                try
                {
                    AddTrayIcon();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to restore tray icon: {ex.Message}");
                }
            }
            else if (message == ShowTrayMenuMessage)
            {
                if (_pendingMenuPosition is Point position)
                {
                    _pendingMenuPosition = null;
                    ShowContextMenu(position);
                }

                return IntPtr.Zero;
            }
            else if (message == TrayCallbackMessage)
            {
                uint notification = unchecked((ushort)lParam.ToInt64());
                if (notification == WmLButtonDoubleClick || (_usesVersion4 && notification == NinKeySelect))
                {
                    _openRequested();
                }
                else if (notification == (_usesVersion4 ? WmContextMenu : WmRButtonUp))
                {
                    Point position;
                    if (_usesVersion4)
                    {
                        long coordinates = wParam.ToInt64();
                        position = new Point
                        {
                            X = unchecked((short)coordinates),
                            Y = unchecked((short)(coordinates >> 16))
                        };
                    }
                    else if (!GetCursorPos(out position))
                    {
                        return IntPtr.Zero;
                    }

                    // Finish the shell callback before entering the modal menu loop.
                    if (!_disposed && !_showingMenu && !_pendingMenuPosition.HasValue)
                    {
                        _pendingMenuPosition = position;
                        if (!PostMessage(_trayWindowHandle, ShowTrayMenuMessage, IntPtr.Zero, IntPtr.Zero))
                        {
                            _pendingMenuPosition = null;
                            ShowContextMenu(position);
                        }
                    }
                }

                return IntPtr.Zero;
            }

            return DefSubclassProc(windowHandle, message, wParam, lParam);
        }

        private void ShowContextMenu(Point position)
        {
            if (_showingMenu || _disposed)
            {
                return;
            }

            IntPtr menu = CreatePopupMenu();
            if (menu == IntPtr.Zero)
            {
                return;
            }

            _showingMenu = true;
            Action? selectedAction = null;
            try
            {
                var actions = new Dictionary<uint, Action>();
                uint commandId = WindowMenuCommandBase;
                foreach (var window in _getWindows())
                {
                    if (commandId > LastMenuCommand)
                    {
                        break;
                    }

                    string title = string.IsNullOrWhiteSpace(window.Title)
                        ? "TxtAIEditor"
                        : window.Title;
                    if (AppendMenu(menu, MfString, commandId, title))
                    {
                        actions[commandId] = window.Activate;
                        commandId++;
                    }
                }

                AppendMenu(menu, MfSeparator, 0, null);
                AttachQuickNotesMenu(menu, actions, commandId);
                AppendMenu(menu, _quickNotes.CanOpenAll() ? MfString : MfString | MfGrayed,
                    OpenAllNotesCommand, _quickNotes.OpenAllText);
                AppendMenu(menu, MfString, OpenMenuCommand, _openText);
                AppendMenu(menu, MfString, CloseMenuCommand, _closeText);
                IntPtr previousForegroundWindow = GetForegroundWindow();
                if (!SetForegroundWindow(_trayWindowHandle))
                {
                    Debug.WriteLine("Failed to foreground the tray menu window.");
                }

                uint command;
                try
                {
                    command = TrackPopupMenu(
                        menu,
                        TpmRightButton | TpmReturnCommand,
                        position.X,
                        position.Y,
                        0,
                        _trayWindowHandle,
                        IntPtr.Zero);

                    if (_disposed)
                    {
                        return;
                    }

                    // Queue the tray menu workaround before a command can pump more messages.
                    PostMessage(_trayWindowHandle, WmNull, IntPtr.Zero, IntPtr.Zero);

                    // Activate the selected editor while the tray window still owns the foreground.
                    if (command == OpenMenuCommand)
                    {
                        _openRequested();
                        return;
                    }

                    if (command >= WindowMenuCommandBase && command < commandId)
                    {
                        actions[command]();
                        return;
                    }
                }
                finally
                {
                    if (!_disposed)
                    {
                        if (GetForegroundWindow() == _trayWindowHandle &&
                            previousForegroundWindow != IntPtr.Zero &&
                            previousForegroundWindow != _trayWindowHandle)
                        {
                            SetForegroundWindow(previousForegroundWindow);
                        }
                    }
                }

                if (command == CloseMenuCommand)
                {
                    selectedAction = _closeRequested;
                }
                else if (command == AddNoteCommand)
                {
                    selectedAction = _quickNotes.Add;
                }
                else if (command == OpenAllNotesCommand)
                {
                    selectedAction = _quickNotes.OpenAll;
                }
                else
                {
                    actions.TryGetValue(command, out selectedAction);
                }
            }
            finally
            {
                DestroyMenu(menu);
                _populateNotesSubmenu = null;
                _notesSubmenu = IntPtr.Zero;
                _noteRows?.Dispose();
                _noteRows = null;
                _showingMenu = false;
            }
            selectedAction?.Invoke();
        }

        private void AttachQuickNotesMenu(IntPtr menu, Dictionary<uint, Action> actions, uint commandId)
        {
            IntPtr submenu = CreatePopupMenu();
            if (submenu == IntPtr.Zero)
            {
                return;
            }

            if (!AppendMenu(menu, MfPopup, (nuint)submenu, _quickNotes.Title))
            {
                DestroyMenu(submenu);
                return;
            }

            AppendMenu(submenu, MfString, AddNoteCommand, _quickNotes.AddText);
            _notesSubmenu = submenu;
            _populateNotesSubmenu = () => PopulateQuickNotesMenu(submenu, actions, commandId);
        }

        private void PopulateQuickNotesMenu(IntPtr submenu, Dictionary<uint, Action> actions, uint commandId)
        {
            TrayQuickNoteItems notes = _quickNotes.GetItems();
            AppendMenu(submenu, MfSeparator, 0, null);
            if (notes.Status is string status)
            {
                AppendMenu(submenu, MfString | MfGrayed, 0, EscapeMenuLabel(status));
            }
            if (notes.Items.Count == 0)
            {
                return;
            }

            try
            {
                _noteRows = new TrayQuickNoteRows(_dpiWindowHandle, submenu, _quickNotes.DeleteText);
            }
            catch (Exception ex) when (AppErrorHandler.IsRecoverable(ex))
            {
                Debug.WriteLine($"Failed to initialize quick note menu buttons: {ex.Message}");
            }
            foreach (TrayQuickNoteItem note in notes.Items)
            {
                if (commandId >= LastMenuCommand)
                {
                    break;
                }

                if (_noteRows?.Append(commandId, note) == true)
                {
                    actions.Add(commandId++, note.Open);
                    continue;
                }

                if (AppendMenu(submenu, MfString, commandId, EscapeMenuLabel(note.Title)))
                {
                    actions.Add(commandId++, note.Open);
                }
                if (AppendMenu(submenu, MfString, commandId, EscapeMenuLabel(note.DeleteLabel)))
                {
                    actions.Add(commandId++, () => note.Delete());
                }
            }
        }

        private static string EscapeMenuLabel(string label) =>
            label.Replace("&", "&&", StringComparison.Ordinal).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NotifyIconData
        {
            public uint Size;
            public IntPtr WindowHandle;
            public uint Id;
            public uint Flags;
            public uint CallbackMessage;
            public IntPtr IconHandle;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Tip;

            public uint State;
            public uint StateMask;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string Info;

            public uint TimeoutOrVersion;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string InfoTitle;

            public uint InfoFlags;
            public Guid GuidItem;
            public IntPtr BalloonIconHandle;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Point
        {
            public int X;
            public int Y;
        }

        private delegate IntPtr SubclassProc(
            IntPtr windowHandle,
            uint message,
            IntPtr wParam,
            IntPtr lParam,
            nuint subclassId,
            nuint referenceData);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "Shell_NotifyIconW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "LoadImageW")]
        private static extern IntPtr LoadImage(
            IntPtr instance,
            string name,
            uint type,
            int desiredWidth,
            int desiredHeight,
            uint loadFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr iconHandle);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateWindowExW")]
        private static extern IntPtr CreateWindowEx(
            uint extendedStyle,
            string className,
            string? windowName,
            uint style,
            int x,
            int y,
            int width,
            int height,
            IntPtr parent,
            IntPtr menu,
            IntPtr instance,
            IntPtr parameter);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(IntPtr windowHandle);

        [DllImport("comctl32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowSubclass(
            IntPtr windowHandle,
            SubclassProc subclassProc,
            nuint subclassId,
            nuint referenceData);

        [DllImport("comctl32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RemoveWindowSubclass(
            IntPtr windowHandle,
            SubclassProc subclassProc,
            nuint subclassId);

        [DllImport("comctl32.dll")]
        private static extern IntPtr DefSubclassProc(IntPtr windowHandle, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessage(string message);

        [DllImport("user32.dll")]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AppendMenu(IntPtr menu, uint flags, nuint itemId, string? text);

        [DllImport("user32.dll")]
        private static extern uint TrackPopupMenu(
            IntPtr menu,
            uint flags,
            int x,
            int y,
            int reserved,
            IntPtr windowHandle,
            IntPtr rectangle);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyMenu(IntPtr menu);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out Point point);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr windowHandle);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(
            IntPtr windowHandle,
            uint message,
            IntPtr wParam,
            IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
    }

    internal sealed record TrayWindowItem(string Title, Action Activate);

    internal sealed record TrayQuickNotesMenu(
        string Title, string AddText, string OpenAllText, string DeleteText,
        Action Add, Action OpenAll, Func<bool> CanOpenAll, Func<TrayQuickNoteItems> GetItems);

    internal sealed record TrayQuickNoteItems(IReadOnlyList<TrayQuickNoteItem> Items, string? Status);

    internal sealed record TrayQuickNoteItem(string Title, string DeleteLabel, Action Open, Func<bool> Delete);
}
