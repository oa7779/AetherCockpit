using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace AetherScreensaver;

internal sealed class SaverPreviewWindow : Window
{
    private readonly nint _parent;
    private readonly MainframeScene _preview = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private bool _closed;

    internal SaverPreviewWindow(nint parent)
    {
        _parent = parent;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = false;
        Background = Brushes.Black;
        Width = 320;
        Height = 180;
        Content = _preview;
        SourceInitialized += (_, _) => AttachToParent();
        Loaded += (_, _) =>
        {
            _timer.Tick += Tick;
            if (IsVisible) _timer.Start();
        };
        IsVisibleChanged += (_, _) => { if (IsVisible && IsLoaded) _timer.Start(); else _timer.Stop(); };
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            _timer.Tick -= Tick;
            _preview.Dispose();
        };
    }

    private void Tick(object? sender, EventArgs e)
    {
        if (_closed) return;
        if (!IsWindow(_parent) || !ResizePreview())
        {
            Close();
            return;
        }
        _preview.Advance();
    }

    private void AttachToParent()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(handle, -16);
        SetWindowLong(handle, -16, (style & ~unchecked((int)0x80000000)) | 0x40000000);
        Marshal.SetLastPInvokeError(0);
        if (SetParent(handle, _parent) == 0 && Marshal.GetLastPInvokeError() != 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        ResizePreview();
    }

    private bool ResizePreview()
    {
        if (!IsWindow(_parent) || !GetClientRect(_parent, out var rect)) return false;
        var width = Math.Max(1, rect.Right);
        var height = Math.Max(1, rect.Bottom);
        return SetWindowPos(new WindowInteropHelper(this).Handle, 0, 0, 0, width, height, 0x14);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectNative { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetParent(nint child, nint parent);
    [DllImport("user32.dll", SetLastError = true)] private static extern int GetWindowLong(nint h, int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowLong(nint h, int index, int value);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint h);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetClientRect(nint h, out RectNative rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(
        nint h, nint after, int x, int y, int width, int height, uint flags);
}
