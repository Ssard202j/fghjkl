using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace LayoutSwitcher;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayAppContext());
    }
}

internal sealed class TrayAppContext : ApplicationContext
{
    private readonly NotifyIcon tray;
    private readonly HotkeyWindow window;
    private readonly List<IntPtr> layouts;
    private readonly List<string> layoutNames;
    private string? originalText;
    private IntPtr originalLayout;
    private int nextIndex;
    private DateTime lastHotkey = DateTime.MinValue;

    public TrayAppContext()
    {
        (layouts, layoutNames) = Layouts.ReadWindowsOrder();
        tray = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "Layout Switcher — натисни \\",
            Visible = true,
            ContextMenuStrip = new ContextMenuStrip()
        };
        tray.ContextMenuStrip.Items.Add("Про програму", null, (_, _) =>
            MessageBox.Show("Виділи текст і натисни \\ . Повторні натискання перебирають розкладки у порядку Windows.\n\nПрацює у фоні.", "Layout Switcher"));
        tray.ContextMenuStrip.Items.Add("Вихід", null, (_, _) => ExitThread());
        window = new HotkeyWindow(OnHotkey);
        if (layouts.Count < 2)
            tray.ShowBalloonTip(4000, "Layout Switcher", "Знайдено менше двох розкладок. Перевір мовні параметри Windows.", ToolTipIcon.Warning);
    }

    private void OnHotkey()
    {
        if ((DateTime.Now - lastHotkey).TotalMilliseconds < 250) return;
        lastHotkey = DateTime.Now;
        if (layouts.Count < 2) return;

        try
        {
            // Save clipboard contents, copy selected text, then restore clipboard after pasting.
            IDataObject? previousClipboard = null;
            try { previousClipboard = Clipboard.GetDataObject(); } catch { }
            SendKeys.SendWait("^c");
            Thread.Sleep(120);
            string selected = Clipboard.ContainsText() ? Clipboard.GetText() : "";
            if (string.IsNullOrEmpty(selected))
            {
                tray.ShowBalloonTip(1500, "Layout Switcher", "Спочатку виділи текст.", ToolTipIcon.Info);
                return;
            }

            IntPtr active = Layouts.GetForegroundLayout();
            bool newSelection = originalText is null || !string.Equals(selected, LastConvertedText, StringComparison.Ordinal);
            if (newSelection)
            {
                originalText = selected;
                originalLayout = Layouts.MatchLayout(active, layouts);
                int sourceIndex = layouts.IndexOf(originalLayout);
                if (sourceIndex < 0) sourceIndex = 0;
                nextIndex = (sourceIndex + 1) % layouts.Count;
            }

            IntPtr target = layouts[nextIndex];
            string converted = LayoutConverter.Convert(originalText!, originalLayout, target);
            Clipboard.SetText(converted);
            SendKeys.SendWait("^v");
            Thread.Sleep(80);
            LastConvertedText = converted;
            nextIndex = (nextIndex + 1) % layouts.Count;
            tray.Text = "Layout Switcher — " + Layouts.NameOf(target);
            try
            {
                if (previousClipboard is not null) Clipboard.SetDataObject(previousClipboard, true);
            }
            catch { }
        }
        catch (Exception ex)
        {
            tray.ShowBalloonTip(2500, "Layout Switcher", "Не вдалося перетворити текст: " + ex.Message, ToolTipIcon.Error);
        }
    }

    private string? LastConvertedText { get; set; }

    protected override void ExitThreadCore()
    {
        window.Dispose();
        tray.Visible = false;
        tray.Dispose();
        base.ExitThreadCore();
    }
}

internal sealed class HotkeyWindow : NativeWindow, IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID = 0x4A31;
    private readonly Action callback;
    private readonly bool registered;

    public HotkeyWindow(Action callback)
    {
        this.callback = callback;
        CreateHandle(new CreateParams());
        registered = Native.RegisterHotKey(Handle, HOTKEY_ID, 0, 0xDC); // VK_OEM_5: backslash key
        if (!registered)
            MessageBox.Show("Не вдалося зареєструвати клавішу \\\. Можливо, її вже використовує інша програма.", "Layout Switcher");
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID) callback();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (registered) Native.UnregisterHotKey(Handle, HOTKEY_ID);
        DestroyHandle();
    }
}

internal static class Layouts
{
    public static (List<IntPtr> handles, List<string> names) ReadWindowsOrder()
    {
        var handles = new List<IntPtr>();
        var names = new List<string>();
        using var key = Registry.CurrentUser.OpenSubKey(@"Keyboard Layout\Preload");
        if (key is null) return (handles, names);
        var entries = key.GetValueNames()
            .Select(n => (Name: n, Order: int.TryParse(n, out int v) ? v : int.MaxValue))
            .OrderBy(x => x.Order);
        foreach (var entry in entries)
        {
            string? klid = key.GetValue(entry.Name)?.ToString();
            if (string.IsNullOrWhiteSpace(klid)) continue;
            IntPtr hkl = Native.LoadKeyboardLayout(klid, 0x00000080); // KLF_NOTELLSHELL
            if (hkl == IntPtr.Zero || handles.Contains(hkl)) continue;
            handles.Add(hkl);
            names.Add(NameOf(hkl));
        }
        return (handles, names);
    }

    public static IntPtr GetForegroundLayout()
    {
        IntPtr hwnd = Native.GetForegroundWindow();
        uint thread = Native.GetWindowThreadProcessId(hwnd, out _);
        return Native.GetKeyboardLayout(thread);
    }

    public static IntPtr MatchLayout(IntPtr active, List<IntPtr> list)
    {
        ushort lang = unchecked((ushort)(active.ToInt64() & 0xFFFF));
        return list.FirstOrDefault(h => unchecked((ushort)(h.ToInt64() & 0xFFFF)) == lang, list[0]);
    }

    public static string NameOf(IntPtr hkl)
    {
        int lang = unchecked((ushort)(hkl.ToInt64() & 0xFFFF));
        try { return CultureInfo.GetCultureInfo(lang).DisplayName; }
        catch { return $"Розкладка {lang:X4}"; }
    }
}

internal static class LayoutConverter
{
    public static string Convert(string input, IntPtr source, IntPtr target)
    {
        var output = new StringBuilder(input.Length);
        foreach (char ch in input)
        {
            short key = Native.VkKeyScanEx(ch, source);
            if (key == -1) { output.Append(ch); continue; }
            byte vk = (byte)(key & 0xFF);
            byte shift = (byte)((key >> 8) & 0xFF);
            var state = new byte[256];
            if ((shift & 1) != 0) state[0x10] = 0x80; // Shift
            if ((shift & 2) != 0) state[0x11] = 0x80; // Ctrl
            if ((shift & 4) != 0) state[0x12] = 0x80; // Alt
            var buffer = new StringBuilder(8);
            int count = Native.ToUnicodeEx(vk, Native.MapVirtualKeyEx(vk, 0, target), state, buffer, buffer.Capacity, 0, target);
            if (count > 0 && buffer.Length > 0) output.Append(buffer.ToString(0, Math.Min(count, buffer.Length)));
            else output.Append(ch); // Keep unsupported/dead-key characters unchanged.
        }
        return output.ToString();
    }
}

internal static class Native
{
    [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr LoadKeyboardLayout(string pwszKLID, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] public static extern IntPtr GetKeyboardLayout(uint idThread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern short VkKeyScanEx(char ch, IntPtr dwhkl);
    [DllImport("user32.dll")] public static extern uint MapVirtualKeyEx(uint uCode, uint uMapType, IntPtr dwhkl);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int ToUnicodeEx(uint wVirtKey, uint wScanCode, byte[] lpKeyState, StringBuilder pwszBuff, int cchBuff, uint wFlags, IntPtr dwhkl);
}
