using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AudioSwitch.NativeUi;

internal static class NativeDialogHelper
{
    private const uint MbOk = 0x00000000;
    private const uint MbYesNo = 0x00000004;
    private const uint MbIconQuestion = 0x00000020;
    private const uint MbIconWarning = 0x00000030;
    private const uint MbIconInfo = 0x00000040;
    private const uint MbTopmost = 0x00040000;
    private const int IdYes = 6;

    public static bool ConfirmYesNo(string text, string caption, bool warning = false, IntPtr owner = default)
    {
        uint flags = MbYesNo | MbTopmost | (warning ? MbIconWarning : MbIconQuestion);
        return MessageBoxW(owner, text, caption, flags) == IdYes;
    }

    public static void ShowInfo(string text, string caption, bool warning = false, IntPtr owner = default)
    {
        uint flags = MbOk | MbTopmost | (warning ? MbIconWarning : MbIconInfo);
        MessageBoxW(owner, text, caption, flags);
    }

    public static void OpenExternalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch { }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
