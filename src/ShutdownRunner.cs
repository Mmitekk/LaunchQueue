using System.Diagnostics;

namespace LaunchQueue;

internal static class ShutdownRunner
{
    public static async Task<bool> RunTimerAsync(ShutdownPlan plan, Action<TimeSpan> onTick, Action<string, bool> log, CancellationToken cancellation)
    {
        var total = TimeSpan.FromMinutes(plan.WorkDurationMinutes);
        var sw = Stopwatch.StartNew();
        log($"Таймер запущен: завершение через {plan.WorkDurationMinutes} мин ({DateTime.Now.Add(total):HH:mm:ss})", false);
        try
        {
            while (sw.Elapsed < total)
            {
                var remaining = total - sw.Elapsed;
                if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                onTick(remaining);
                var delay = remaining > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : remaining;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellation);
            }
            onTick(TimeSpan.Zero);
            return true;
        }
        catch (OperationCanceledException)
        {
            log("Таймер завершения отменён.", false);
            return false;
        }
    }

    public static async Task ExecuteShutdownAsync(
        ShutdownPlan plan,
        Action<int, string, string, bool> report,
        Action<string, bool> log,
        CancellationToken cancellation)
    {
        var enabled = plan.Items
            .Select((item, index) => (Item: item, Index: index))
            .Where(x => x.Item.Enabled)
            .ToList();

        if (enabled.Count == 0)
        {
            log("Список программ для закрытия пуст.", false);
        }
        else if (plan.CloseInOrder)
        {
            log($"Закрытие программ по очереди (пауза {plan.DelayBetweenSeconds:0.#} с)…", false);
            for (var i = 0; i < enabled.Count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var (item, index) = enabled[i];
                await CloseItemAsync(item, index, plan.ForceClose, report, cancellation);
                if (i + 1 < enabled.Count && plan.DelayBetweenSeconds > 0)
                    await Task.Delay(TimeSpan.FromSeconds((double)plan.DelayBetweenSeconds), cancellation);
            }
        }
        else
        {
            log("Одновременное закрытие всех программ из списка…", false);
            var tasks = enabled.Select(x => CloseItemAsync(x.Item, x.Index, plan.ForceClose, report, cancellation));
            await Task.WhenAll(tasks);
        }

        cancellation.ThrowIfCancellationRequested();
        if (plan.ShutdownComputer)
        {
            log("Выключение компьютера через 30 с (отмена: «Отменить выключение ПК» или команда shutdown /a)…", true);
            Process.Start(new ProcessStartInfo
            {
                FileName = "shutdown.exe",
                Arguments = "/s /t 30 /c \"LaunchQueue: время работы истекло — компьютер будет выключен через 30 с\"",
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
        else
        {
            log("Завершение по таймеру выполнено.", false);
        }
    }

    public static void CancelSystemShutdown(Action<string, bool> log)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "shutdown.exe",
                Arguments = "/a",
                CreateNoWindow = true,
                UseShellExecute = false
            });
            p?.WaitForExit(3000);
            log("Команда отмены выключения ПК (shutdown /a) отправлена.", false);
        }
        catch (Exception ex)
        {
            log($"Не удалось отменить выключение ПК: {ex.Message}", true);
        }
    }

    private static List<Process> FindMatchingProcesses(ShutdownItem item)
    {
        var raw = Environment.ExpandEnvironmentVariables(item.FilePath.Trim().Trim('"'));
        var targetPath = raw;
        if (Path.GetExtension(raw).Equals(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(raw))
        {
            var resolved = ShellLinks.ResolveTarget(raw);
            if (!string.IsNullOrWhiteSpace(resolved)) targetPath = resolved;
        }
        var isFullPath = targetPath.Contains(Path.DirectorySeparatorChar) || targetPath.Contains(Path.AltDirectorySeparatorChar);
        var procNameNoExt = Path.GetFileNameWithoutExtension(targetPath);
        var dirPrefix = "";
        if (isFullPath)
        {
            var dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(dir))
                dirPrefix = dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        }

        var result = new List<Process>();
        foreach (var proc in Process.GetProcesses())
        {
            if (proc.Id == Environment.ProcessId) { proc.Dispose(); continue; }
            var matched = false;
            try
            {
                if (isFullPath)
                {
                    var exe = proc.MainModule?.FileName;
                    if (exe is not null)
                    {
                        matched = string.Equals(exe, targetPath, StringComparison.OrdinalIgnoreCase)
                            || (dirPrefix.Length > 0 && exe.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase));
                    }
                }
                if (!matched && !string.IsNullOrWhiteSpace(procNameNoExt))
                    matched = string.Equals(proc.ProcessName, procNameNoExt, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
            {
                if (!string.IsNullOrWhiteSpace(procNameNoExt))
                    matched = string.Equals(proc.ProcessName, procNameNoExt, StringComparison.OrdinalIgnoreCase);
            }
            if (matched) result.Add(proc);
            else proc.Dispose();
        }
        return result;
    }

    private static async Task CloseItemAsync(
        ShutdownItem item,
        int index,
        bool forceClose,
        Action<int, string, string, bool> report,
        CancellationToken cancellation)
    {
        var matches = FindMatchingProcesses(item);
        if (matches.Count == 0)
        {
            report(index, "Не запущена", $"«{item.Name}»: не запущена", false);
            return;
        }

        try
        {
            report(index, "Закрытие…", $"«{item.Name}»: отправка команды закрытия ({matches.Count} проц.)", false);
            var pids = matches.Select(p => (uint)p.Id).ToHashSet();
            var windows = NativeWindows.VisibleWindows(includeOwned: true)
                .Where(w => pids.Contains(w.ProcessId))
                .ToList();
            foreach (var w in windows)
                NativeWindows.RequestClose(w);
            foreach (var p in matches)
            {
                try { if (!p.HasExited) p.CloseMainWindow(); } catch { }
            }

            var sw = Stopwatch.StartNew();
            var timeout = forceClose ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(3);
            while (sw.Elapsed < timeout)
            {
                cancellation.ThrowIfCancellationRequested();
                if (matches.All(p => { try { return p.HasExited; } catch { return true; } }))
                    break;
                await Task.Delay(250, cancellation);
            }

            var alive = matches.Where(p => { try { return !p.HasExited; } catch { return false; } }).ToList();
            if (alive.Count > 0 && forceClose)
            {
                foreach (var p in alive)
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                }
                report(index, "Завершено", $"«{item.Name}»: завершено принудительно ({alive.Count} проц.)", true);
            }
            else if (alive.Count > 0)
            {
                report(index, "Осталась открыта", $"«{item.Name}»: команда закрытия отправлена, но процесс ещё работает ({alive.Count})", true);
            }
            else
            {
                report(index, "Закрыто", $"«{item.Name}»: закрыто", false);
            }
        }
        finally
        {
            foreach (var p in matches) p.Dispose();
        }
    }
}
