using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Workbench
{
    /// <summary>托盘右键菜单项（每次弹出菜单前重新构建，勾选状态实时读取）。</summary>
    public sealed class TrayMenuItem
    {
        public string Text;
        public bool Checked;
        public bool IsDefault;
        public bool Separator;
        public Action OnClick;
        public static TrayMenuItem Sep() => new TrayMenuItem { Separator = true };
        public static TrayMenuItem Item(string text, Action onClick, bool isDefault = false)
            => new TrayMenuItem { Text = text, OnClick = onClick, IsDefault = isDefault };
        public static TrayMenuItem Check(string text, bool isChecked, Action onClick)
            => new TrayMenuItem { Text = text, Checked = isChecked, OnClick = onClick };
    }

    /// <summary>
    /// 零依赖系统托盘：只用 Shell_NotifyIcon + 原生弹出菜单，不引任何 NuGet 包。
    /// 挂靠主窗口的消息钩子；左键点击恢复主窗口，右键弹出由 App 提供的菜单。
    /// </summary>
    public sealed class TrayIcon : IDisposable
    {
        // ── Win32 ──
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct NOTIFYICONDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public int uID;
            public int uFlags;
            public int uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
            public int dwState;
            public int dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
            public int uVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
            public int dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern bool Shell_NotifyIcon(int dwMessage, ref NOTIFYICONDATA lpData);

        [DllImport("user32.dll")]
        static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool AppendMenu(IntPtr hMenu, int uFlags, UIntPtr uIDNewItem, string lpNewItem);
        [DllImport("user32.dll")]
        static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);
        [DllImport("user32.dll")]
        static extern int TrackPopupMenuEx(IntPtr hMenu, int uFlags, int x, int y, IntPtr hWnd, IntPtr lptpm);
        [DllImport("user32.dll")]
        static extern bool DestroyMenu(IntPtr hMenu);
        [DllImport("user32.dll")]
        static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr ExtractIcon(IntPtr hInst, string lpszExeFileName, int nIconIndex);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);
        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int RegisterWindowMessage(string lpString);

        const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
        const int NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04, NIF_INFO = 0x10;
        const int WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203, WM_RBUTTONUP = 0x0205, WM_NULL = 0x0000;
        const int MF_STRING = 0x0000, MF_SEPARATOR = 0x0800, MF_CHECKED = 0x0008;
        const int TPM_RIGHTBUTTON = 0x0002, TPM_RETURNCMD = 0x0100, TPM_BOTTOMALIGN = 0x0020;
        const int NIIF_INFO = 1, NIIF_ERROR = 3;

        readonly Window _win;
        readonly IntPtr _hwnd;
        readonly int _cbMsg;
        NOTIFYICONDATA _data;
        IntPtr _icon;
        bool _added;

        /// <summary>左键点击托盘图标。</summary>
        public Action OnLeftClick;
        /// <summary>每次右键弹出菜单前构建菜单项。</summary>
        public Func<List<TrayMenuItem>> BuildMenu;

        public TrayIcon(Window win)
        {
            _win = win;
            _hwnd = new WindowInteropHelper(win).Handle;
            _cbMsg = RegisterWindowMessage("WorkbenchTrayMsg");
            Create();
        }

        public bool Visible => _added;

        void Create()
        {
            string exe = Environment.ProcessPath ?? "";
            _icon = string.IsNullOrEmpty(exe) ? IntPtr.Zero : ExtractIcon(IntPtr.Zero, exe, 0);
            if (_icon == IntPtr.Zero) _icon = LoadIcon(IntPtr.Zero, (IntPtr)32512);   // IDI_APPLICATION

            _data = new NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = _cbMsg,
                hIcon = _icon,
                szTip = "本地 AI 工作台",
            };
            _added = Shell_NotifyIcon(NIM_ADD, ref _data);

            var src = HwndSource.FromHwnd(_hwnd);
            src?.AddHook(WndProc);
        }

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == _cbMsg)
            {
                int mouse = (int)(lParam.ToInt64() & 0xFFFF);
                if (mouse == WM_LBUTTONUP || mouse == WM_LBUTTONDBLCLK)
                {
                    OnLeftClick?.Invoke();
                    handled = true;
                }
                else if (mouse == WM_RBUTTONUP)
                {
                    ShowMenu();
                    handled = true;
                }
            }
            return IntPtr.Zero;
        }

        void ShowMenu()
        {
            var items = BuildMenu?.Invoke() ?? new List<TrayMenuItem>();
            var menu = CreatePopupMenu();
            var actions = new Dictionary<uint, Action>();
            try
            {
                uint id = 0;
                uint def = 0;
                foreach (var it in items)
                {
                    id++;
                    if (it == null || it.Separator)
                    {
                        AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);
                        continue;
                    }
                    AppendMenu(menu, MF_STRING | (it.Checked ? MF_CHECKED : 0), (UIntPtr)id, it.Text);
                    actions[id] = it.OnClick;
                    if (it.IsDefault) def = id;
                }
                if (def > 0) SetMenuDefaultItem(menu, def, 0);

                GetCursorPos(out var p);
                SetForegroundWindow(_hwnd);
                int cmd = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_BOTTOMALIGN, p.X, p.Y, _hwnd, IntPtr.Zero);
                PostMessage(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);   // 让菜单正常关闭

                if (cmd > 0 && actions.TryGetValue((uint)cmd, out var act)) act?.Invoke();
            }
            finally { DestroyMenu(menu); }
        }

        /// <summary>气泡提示（Windows 通知中心 / 托盘气泡）。</summary>
        public void ShowBalloon(string title, string text, bool error = false)
        {
            if (!_added) return;
            try
            {
                if (title != null && title.Length > 60) title = title.Substring(0, 60);
                if (text != null && text.Length > 240) text = text.Substring(0, 240);
                _data.uFlags = NIF_INFO;
                _data.szInfoTitle = title ?? "";
                _data.szInfo = text ?? "";
                _data.dwInfoFlags = error ? NIIF_ERROR : NIIF_INFO;
                Shell_NotifyIcon(NIM_MODIFY, ref _data);
            }
            catch { }
        }

        /// <summary>勾选状态变化后刷新（菜单每次弹出时重新构建，无需额外操作）。</summary>
        public void Refresh() { }

        public void Dispose()
        {
            try
            {
                if (_added) { _data.uFlags = 0; Shell_NotifyIcon(NIM_DELETE, ref _data); }
                if (_icon != IntPtr.Zero) DestroyIcon(_icon);
                _added = false;
            }
            catch { }
        }
    }
}
