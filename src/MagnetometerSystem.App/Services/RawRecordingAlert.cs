using System.Diagnostics;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Controls;

namespace MagnetometerSystem.App.Services;

/// <summary>故障在主窗口统一提醒，切换页面或卸载连接视图不影响提醒。</summary>
internal static class RawRecordingAlert
{
    private const uint Add = 0, Delete = 2, Icon = 2, Tip = 4, Info = 16, Error = 3, NoSound = 16, Tray = 2;
    private static uint _next;

    public static async void Show(Window owner, string message, bool warning = false)
    {
        try
        {
            try { (warning ? SystemSounds.Exclamation : SystemSounds.Hand).Play(); }
            catch (Exception ex) { Trace.TraceWarning($"系统提示音不可用: {ex.Message}"); }
            if (owner.IsActive && owner.WindowState != WindowState.Minimized)
            {
                if (warning) return; // 前台已有常驻空间横幅，不用弹窗遮住采集操作。
                // 自定义窗口不会像系统警告框那样再次播放提示音。
                var panel = new StackPanel { Margin = new Thickness(20) };
                var dialog = new Window
                {
                    Owner = owner, Title = "原始报文", Content = panel, Width = 520,
                    SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
                };
                panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
                var close = new Button
                {
                    Content = "知道了", IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right,
                    MinWidth = 90, Margin = new Thickness(0, 16, 0, 0)
                };
                close.Click += (_, _) => dialog.Close();
                panel.Children.Add(close);
                dialog.ShowDialog();
                return;
            }

            IntPtr handle = new WindowInteropHelper(owner).Handle;
            var flash = new Flash { Size = (uint)Marshal.SizeOf<Flash>(), Handle = handle, Flags = Tray, Count = 5 };
            FlashWindowEx(ref flash);
            var data = new Notice
            {
                Size = (uint)Marshal.SizeOf<Notice>(), Handle = handle, Id = ++_next,
                Flags = Icon | Tip | Info, IconHandle = LoadIcon(IntPtr.Zero, new IntPtr(warning ? 32515 : 32513)),
                Tooltip = "磁力仪数据采集与分析系统", Title = "原始报文", InfoFlags = (warning ? 2u : Error) | NoSound,
                Text = message.Length > 200 ? message[..196] + "…" : message
            };
            if (!Shell_NotifyIcon(Add, ref data))
            {
                Trace.TraceWarning("无法显示原始报文系统通知，请查看主窗口横幅。");
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(20));
            Shell_NotifyIcon(Delete, ref data);
        }
        catch (Exception) { Trace.TraceError("原始报文提醒失败。"); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Flash
    {
        public uint Size;
        public IntPtr Handle;
        public uint Flags, Count, Timeout;
    }

    // NOTIFYICONDATAW，固定字段宽度与 Windows SDK 保持一致。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Notice
    {
        public uint Size;
        public IntPtr Handle;
        public uint Id, Flags, Callback;
        public IntPtr IconHandle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tooltip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Text;
        public uint Timeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags;
        public Guid Guid;
        public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint action, ref Notice notice);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr resource);
    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref Flash flash);
}
