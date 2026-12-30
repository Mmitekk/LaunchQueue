using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LaunchQueue;

public static class ShellLinks
{
    public static string ResolveTarget(string file)
    {
        if (!Path.GetExtension(file).Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return file;
        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!);
            shortcut = ((dynamic)shell!).CreateShortcut(file);
            string target = ((dynamic)shortcut).TargetPath;
            return Environment.ExpandEnvironmentVariables(target);
        }
        catch (COMException) { return ""; }
        finally
        {
            if (shortcut is not null) Marshal.FinalReleaseComObject(shortcut);
            if (shell is not null) Marshal.FinalReleaseComObject(shell);
        }
    }

    public static void Create(string file, string profile)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!);
            shortcut = ((dynamic)shell!).CreateShortcut(file);
            dynamic link = shortcut;
            link.TargetPath = Environment.ProcessPath!;
            link.Arguments = $"--profile {QuoteArgument(Path.GetFullPath(profile))} --run --close-after";
            link.WorkingDirectory = AppContext.BaseDirectory;
            link.Description = "Запустить сохранённую очередь LaunchQueue";
            link.IconLocation = Environment.ProcessPath + ",0";
            link.Save();
        }
        finally
        {
            if (shortcut is not null) Marshal.FinalReleaseComObject(shortcut);
            if (shell is not null) Marshal.FinalReleaseComObject(shell);
        }
    }

    public static string QuoteArgument(string value)
    {
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in value)
        {
            if (c == '\\') { slashes++; continue; }
            result.Append('\\', c == '"' ? slashes * 2 + 1 : slashes);
            slashes = 0;
            result.Append(c);
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }
}

internal static class NativeWindows
{
    private delegate bool EnumWindowsProc(nint window, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumWindowsProc callback, nint parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint window, StringBuilder buffer, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint window, StringBuilder buffer, int maxCount);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("oleacc.dll")] private static extern int AccessibleObjectFromWindow(nint hwnd, uint dwId, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object? ppvObject);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rectangle);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rect rectangle);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, uint attribute, out int value, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public nuint DefaultHeap;
        public uint ModuleId, Threads, ParentProcessId;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }
    internal sealed record WindowInfo(nint Handle, uint ProcessId);

    public static List<WindowInfo> VisibleWindows(bool includeOwned = false)
    {
        var result = new List<WindowInfo>();
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window)) return true;
            if (!includeOwned && GetWindow(window, 4) != 0) return true;
            if (DwmGetWindowAttribute(window, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            if (!GetWindowRect(window, out var rect) || rect.Right - rect.Left < 80 || rect.Bottom - rect.Top < 50) return true;
            GetWindowThreadProcessId(window, out var pid);
            if (pid != Environment.ProcessId) result.Add(new(window, pid));
            return true;
        }, 0);
        return result;
    }

    public static void ExpandProcessFamily(HashSet<uint> family)
    {
        if (family.Count == 0) return;
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == -1) return;
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>(), ExeFile = "" };
            var pairs = new List<(uint Id, uint Parent)>();
            if (Process32FirstW(snapshot, ref entry))
                do { pairs.Add((entry.ProcessId, entry.ParentProcessId)); } while (Process32NextW(snapshot, ref entry));
            bool changed;
            do
            {
                changed = false;
                foreach (var pair in pairs)
                    if (family.Contains(pair.Parent)) changed |= family.Add(pair.Id);
            } while (changed);
        }
        finally { CloseHandle(snapshot); }
    }

    public static bool MatchesExecutable(uint pid, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
        { return false; }
    }

    public static bool MatchesDirectoryTree(uint pid, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) return false;
        var root = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrWhiteSpace(root)) return false;
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            var exe = process.MainModule?.FileName;
            return exe is not null && exe.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
        { return false; }
    }

    public static string GetWindowTitle(nint handle)
    {
        var sb = new StringBuilder(512);
        return GetWindowTextW(handle, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    public static bool IsLauncherProgressWindow(WindowInfo window)
    {
        var title = GetWindowTitle(window.Handle).Trim();
        if (title.Equals("Launcher", StringComparison.OrdinalIgnoreCase)) return true;
        if (title.StartsWith("Launching", StringComparison.OrdinalIgnoreCase)) return true;
        if (title.Contains("Соединение с базой", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsOkLabel(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var normalized = text.Replace("&", "").Trim();
        return normalized.Equals("OK", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("ОК", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<(bool Clicked, string Method)> ClickOkAsync(WindowInfo window, CancellationToken cancellation)
    {
        if (!IsOpen(window)) return (false, "окно уже закрыто");

        // 1. Standard Win32 / WinForms Button child window
        nint win32Button = 0;
        EnumChildWindows(window.Handle, (child, _) =>
        {
            if (!IsWindowVisible(child) || !IsWindowEnabled(child)) return true;
            var cls = new StringBuilder(64);
            GetClassNameW(child, cls, cls.Capacity);
            if (!cls.ToString().Equals("Button", StringComparison.OrdinalIgnoreCase)) return true;
            if (IsOkLabel(GetWindowTitle(child)))
            {
                win32Button = child;
                return false;
            }
            return true;
        }, 0);
        if (win32Button != 0)
        {
            PostMessageW(win32Button, 0x00F5, 0, 0); // BM_CLICK
            return (true, "Win32-кнопка OK");
        }

        // 2. Accessibility (MSAA / oleacc) — works for Qt5 (MonstroNexus / BAS) and many custom UI frameworks
        if (TryClickOkViaMsaa(window.Handle))
            return (true, "MSAA-кнопка OK");

        // 3. Targeted fallback for MonstroNexus / FastExecuteScript (Qt5) bottom-right OK button next to Cancel
        var title = GetWindowTitle(window.Handle);
        if ((title.Contains("MonstroNexus", StringComparison.OrdinalIgnoreCase)
            || title.Contains("FastExecuteScript", StringComparison.OrdinalIgnoreCase))
            && GetClientRect(window.Handle, out var clientRect))
        {
            cancellation.ThrowIfCancellationRequested();
            if (IsIconic(window.Handle))
            {
                ShowWindowAsync(window.Handle, 9);
                await Task.Delay(200, cancellation);
                GetClientRect(window.Handle, out clientRect);
            }
            SetForegroundWindow(window.Handle);
            await Task.Delay(120, cancellation);
            var dpi = GetDpiForWindow(window.Handle);
            var scale = dpi > 0 ? dpi / 96.0 : 1.0;
            var width = clientRect.Right - clientRect.Left;
            var height = clientRect.Bottom - clientRect.Top;
            // OK button sits immediately to the left of Cancel in the bottom-right corner
            var offsetX = title.Contains("FastExecuteScript", StringComparison.OrdinalIgnoreCase) ? 136 : 135;
            var offsetY = title.Contains("FastExecuteScript", StringComparison.OrdinalIgnoreCase) ? 28 : 24;
            var clientX = Math.Max(0, width - (int)Math.Round(offsetX * scale));
            var clientY = Math.Max(0, height - (int)Math.Round(offsetY * scale));
            nint lParam = (nint)((clientY << 16) | (clientX & 0xFFFF));
            PostMessageW(window.Handle, 0x0200, 0, lParam); // WM_MOUSEMOVE
            await Task.Delay(40, cancellation);
            PostMessageW(window.Handle, 0x0201, 1, lParam); // WM_LBUTTONDOWN
            await Task.Delay(60, cancellation);
            PostMessageW(window.Handle, 0x0202, 0, lParam); // WM_LBUTTONUP
            return (true, $"клик по кнопке OK ({title}, {clientX},{clientY})");
        }

        return (false, "кнопка OK не найдена");
    }

    private static bool TryClickOkViaMsaa(nint hwnd)
    {
        try
        {
            var iidAccessible = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71");
            const uint OBJID_CLIENT = 0xFFFFFFFC;
            var hr = AccessibleObjectFromWindow(hwnd, OBJID_CLIENT, ref iidAccessible, out var obj);
            if (hr != 0 || obj is null) return false;
            var visited = 0;
            return FindAndInvokeOk(obj, 0, ref visited);
        }
        catch { return false; }
    }

    private static bool FindAndInvokeOk(object node, int depth, ref int visited)
    {
        const int ROLE_SYSTEM_PUSHBUTTON = 0x2B;
        if (depth > 10 || ++visited > 600) return false;
        try
        {
            dynamic acc = node;
            int childCount = 0;
            try { childCount = (int)acc.accChildCount; } catch { }
            for (var i = 1; i <= childCount && visited <= 600; i++)
            {
                object? childObj = null;
                try { childObj = acc.get_accChild(i); } catch { }
                if (childObj is null)
                {
                    // Simple element represented by child index on parent
                    string? name = null;
                    int role = 0;
                    try { name = (string?)acc.get_accName(i); } catch { }
                    try { role = Convert.ToInt32(acc.get_accRole(i)); } catch { }
                    if (role == ROLE_SYSTEM_PUSHBUTTON && IsOkLabel(name))
                    {
                        acc.accDoDefaultAction(i);
                        return true;
                    }
                }
                else
                {
                    string? name = null;
                    int role = 0;
                    try { name = (string?)((dynamic)childObj).get_accName(0); } catch { }
                    try { role = Convert.ToInt32(((dynamic)childObj).get_accRole(0)); } catch { }
                    if (role == ROLE_SYSTEM_PUSHBUTTON && IsOkLabel(name))
                    {
                        ((dynamic)childObj).accDoDefaultAction(0);
                        return true;
                    }
                    if (FindAndInvokeOk(childObj, depth + 1, ref visited)) return true;
                }
            }
        }
        catch { }
        return false;
    }

    public static bool IsOpen(WindowInfo window)
    {
        GetWindowThreadProcessId(window.Handle, out var pid);
        return pid == window.ProcessId && IsWindowVisible(window.Handle);
    }

    public static bool RequestClose(WindowInfo window)
    {
        // Recheck ownership because the handle may have been reused during the delay.
        return IsOpen(window) && PostMessageW(window.Handle, 0x0010, 0, 0);
    }

    public static async Task<bool> PlaceAsync(nint handle, Screen? screen, WindowMode mode, CancellationToken cancellation)
    {
        if (screen is not null || mode != WindowMode.Normal)
        {
            ShowWindowAsync(handle, 9);
            await Task.Delay(120, cancellation);
        }
        if (screen is not null)
        {
            if (!GetWindowRect(handle, out var rect)) return false;
            var area = screen.WorkingArea;
            var width = Math.Min(Math.Max(rect.Right - rect.Left, 160), area.Width);
            var height = Math.Min(Math.Max(rect.Bottom - rect.Top, 100), area.Height);
            var x = area.Left + (area.Width - width) / 2;
            var y = area.Top + (area.Height - height) / 2;
            if (!SetWindowPos(handle, 0, x, y, width, height, 0x0014)) return false;
        }
        if (mode == WindowMode.Maximized) ShowWindowAsync(handle, 3);
        if (mode == WindowMode.Minimized) ShowWindowAsync(handle, 6);
        await Task.Delay(180, cancellation);
        if (screen is null || IsIconic(handle)) return true;
        return Screen.FromHandle(handle).DeviceName == screen.DeviceName;
    }
}
