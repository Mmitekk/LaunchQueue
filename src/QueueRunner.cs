using System.Collections.Concurrent;
using System.Diagnostics;

namespace LaunchQueue;

public sealed record RunMessage(int ItemIndex, string Status, string Detail, bool Warning = false, bool Error = false);
public sealed record RunResult(int Started, int Failed, int Warnings, bool Cancelled);

public sealed class QueueRunner
{
    private readonly Action<RunMessage> report;
    public QueueRunner(Action<RunMessage> report) => this.report = report;

    public async Task<RunResult> RunAsync(QueueProfile profile, CancellationToken cancellation)
    {
        ProfileStore.Validate(profile);
        var enabled = profile.Items.Select((item, index) => (Item: item.Copy(), Index: index)).Where(x => x.Item.Enabled).ToList();
        var watchers = new List<Task<int>>();
        var processOwners = new ConcurrentDictionary<uint, int>();
        var started = 0;
        var failed = 0;
        var warnings = 0;
        var cancelled = false;
        var lastStart = Stopwatch.StartNew();
        using var watchCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        try
        {
            for (var position = 0; position < enabled.Count; position++)
            {
                var (item, index) = enabled[position];
                if (position > 0)
                {
                    var interval = TimeSpan.FromSeconds((double)(item.DelaySeconds ?? profile.DefaultDelaySeconds));
                    var remaining = interval - lastStart.Elapsed;
                    while (remaining > TimeSpan.Zero)
                    {
                        report(new(index, $"Через {Math.Ceiling(remaining.TotalSeconds)} с", $"Ожидание перед «{item.Name}»"));
                        await Task.Delay(remaining > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : remaining, cancellation);
                        remaining = interval - lastStart.Elapsed;
                    }
                }
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    var path = Environment.ExpandEnvironmentVariables(item.FilePath);
                    if (!File.Exists(path)) throw new FileNotFoundException("Файл программы не найден", path);
                    var directory = string.IsNullOrWhiteSpace(item.WorkingDirectory)
                        ? Path.GetDirectoryName(path)! : Environment.ExpandEnvironmentVariables(item.WorkingDirectory);
                    if (!Directory.Exists(directory)) throw new DirectoryNotFoundException($"Рабочая папка не найдена: {directory}");
                    var needsWindow = item.Monitor.Length > 0 || item.WindowMode != WindowMode.Normal || item.CloseWindowAfterLaunch || item.ClickOkAfterLaunch;
                    var target = (needsWindow || item.TerminateAfterLaunch) ? ShellLinks.ResolveTarget(path) : "";
                    var before = needsWindow ? NativeWindows.VisibleWindows().Select(w => w.Handle).ToHashSet() : [];
                    report(new(index, "Запуск…", $"Запуск «{item.Name}»"));
                    lastStart.Restart();
                    using var process = Process.Start(new ProcessStartInfo
                    {
                        FileName = path,
                        Arguments = item.Arguments,
                        WorkingDirectory = directory,
                        UseShellExecute = true
                    });
                    started++;
                    uint? pid = null;
                    try { if (process is not null) pid = (uint)process.Id; }
                    catch (InvalidOperationException) { }
                    if (pid.HasValue) processOwners.TryAdd(pid.Value, index);
                    if (item.TerminateAfterLaunch)
                    {
                        var terminateTask = TerminateAfterDelayAsync(item, index, pid, target, watchCancellation.Token);
                        watchers.Add(terminateTask);
                    }
                    if (needsWindow)
                    {
                        var waitSeconds = item.ClickOkAfterLaunch ? Math.Max(profile.WindowWaitSeconds, 90) : profile.WindowWaitSeconds;
                        report(new(index, "Ожидание окна", $"«{item.Name}» запущена; ищем окно до {waitSeconds} с"));
                        var windowTask = WatchWindowAsync(item, index, pid, target, before, processOwners, waitSeconds, watchCancellation.Token);
                        if (item.CloseWindowAfterLaunch || item.ClickOkAfterLaunch)
                        {
                            warnings += await windowTask;
                            lastStart.Restart();
                        }
                        else watchers.Add(windowTask);
                    }
                    else report(new(index, "Запущено", $"«{item.Name}»: команда запуска выполнена"));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    report(new(index, "Ошибка", $"«{item.Name}»: {ex.Message}", Error: true));
                    if (!profile.ContinueOnError) break;
                }
            }
            if (watchers.Count > 0) warnings += (await Task.WhenAll(watchers)).Sum();
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            watchCancellation.Cancel();
            try { await Task.WhenAll(watchers); } catch (OperationCanceledException) { }
            report(new(-1, "Остановлено", "Очередь остановлена. Дальнейшие запуски, переносы и закрытия отменены; уже отправленное закрытие отменить нельзя."));
        }
        return new(started, failed, warnings, cancelled);
    }

    private async Task<int> TerminateAfterDelayAsync(QueueItem item, int index, uint? processId, string target, CancellationToken cancellation)
    {
        var delay = TimeSpan.FromSeconds((double)item.TerminateDelaySeconds);
        var initialLabel = delay.TotalSeconds >= 60 ? $"{Math.Ceiling(delay.TotalMinutes):0} мин" : $"{delay.TotalSeconds:0} с";
        report(new(index, $"Выкл. через {initialLabel}", $"«{item.Name}»: будет полностью выключена (включая трей) через {initialLabel}"));
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < delay)
        {
            var remaining = delay - timer.Elapsed;
            if (remaining <= TimeSpan.Zero) break;
            if (remaining.TotalSeconds < 60)
            {
                if (remaining.TotalSeconds <= 10 || (int)remaining.TotalSeconds % 10 == 0)
                    report(new(index, $"Выкл. через {Math.Ceiling(remaining.TotalSeconds):0} с", $"«{item.Name}»: до полного выключения {Math.Ceiling(remaining.TotalSeconds):0} с"));
            }
            else if ((int)remaining.TotalSeconds % 60 == 0)
            {
                report(new(index, $"Выкл. через {Math.Ceiling(remaining.TotalMinutes):0} мин", $"«{item.Name}»: до полного выключения {Math.Ceiling(remaining.TotalMinutes):0} мин"));
            }
            await Task.Delay(remaining > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : remaining, cancellation);
        }
        cancellation.ThrowIfCancellationRequested();

        var family = processId.HasValue ? new HashSet<uint> { processId.Value } : [];
        NativeWindows.ExpandProcessFamily(family);
        var resolvedTarget = ShellLinks.ResolveTarget(target);
        var dirPrefix = "";
        var dir = Path.GetDirectoryName(resolvedTarget);
        if (!string.IsNullOrWhiteSpace(dir))
            dirPrefix = dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var procNameNoExt = Path.GetFileNameWithoutExtension(resolvedTarget);

        var targets = new List<Process>();
        foreach (var proc in Process.GetProcesses())
        {
            if (proc.Id == Environment.ProcessId) { proc.Dispose(); continue; }
            var matched = family.Contains((uint)proc.Id);
            if (!matched)
            {
                try
                {
                    var exe = proc.MainModule?.FileName;
                    if (exe is not null)
                        matched = string.Equals(exe, resolvedTarget, StringComparison.OrdinalIgnoreCase)
                            || (dirPrefix.Length > 0 && exe.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase));
                }
                catch { }
            }
            if (!matched && !string.IsNullOrWhiteSpace(procNameNoExt))
                matched = string.Equals(proc.ProcessName, procNameNoExt, StringComparison.OrdinalIgnoreCase);

            if (matched) targets.Add(proc);
            else proc.Dispose();
        }

        if (targets.Count == 0)
        {
            report(new(index, "Уже закрыта", $"«{item.Name}»: к моменту автовыключения программа уже не работала"));
            return 0;
        }

        try
        {
            // Try graceful close first, then kill even if hidden in tray
            var pids = targets.Select(p => (uint)p.Id).ToHashSet();
            foreach (var w in NativeWindows.VisibleWindows(includeOwned: true).Where(w => pids.Contains(w.ProcessId)))
                NativeWindows.RequestClose(w);
            foreach (var p in targets)
            {
                try { if (!p.HasExited) p.CloseMainWindow(); } catch { }
            }
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(2))
            {
                if (targets.All(p => { try { return p.HasExited; } catch { return true; } }))
                    break;
                await Task.Delay(150, cancellation);
            }
            var killed = 0;
            foreach (var p in targets)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill(entireProcessTree: true);
                        killed++;
                    }
                }
                catch { }
            }
            report(new(index, "Выключена", $"«{item.Name}»: выключена полностью ({targets.Count} проц., принудительно: {killed})"));
            return 0;
        }
        finally
        {
            foreach (var p in targets) p.Dispose();
        }
    }

    private async Task<int> CloseWindowAsync(QueueItem item, int index, NativeWindows.WindowInfo window, CancellationToken cancellation)
    {
        var delay = TimeSpan.FromSeconds((double)item.CloseDelaySeconds);
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < delay)
        {
            var remaining = delay - timer.Elapsed;
            if (remaining <= TimeSpan.Zero) break;
            report(new(index, $"До закрытия {Math.Ceiling(remaining.TotalSeconds)} с",
                $"«{item.Name}»: закроем окно через {item.CloseDelaySeconds:0.#} с; следующий шаг пока ожидает"));
            await Task.Delay(remaining > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : remaining, cancellation);
        }
        cancellation.ThrowIfCancellationRequested();
        if (!NativeWindows.IsOpen(window))
        {
            report(new(index, "Окно уже закрыто", $"«{item.Name}»: окно уже закрыто или скрыто, команда закрытия не отправлялась"));
            return 0;
        }
        if (!NativeWindows.RequestClose(window))
        {
            report(new(index, "Закрытие не отправлено", $"«{item.Name}»: Windows не разрешила закрытие окна. Проверьте права приложения; процесс принудительно не завершается.", Warning: true));
            return 1;
        }
        report(new(index, "Закрытие отправлено", $"«{item.Name}»: отправлена обычная команда закрытия окна (как крестик)"));
        timer.Restart();
        while (NativeWindows.IsOpen(window) && timer.Elapsed < TimeSpan.FromSeconds(2))
            await Task.Delay(100, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (NativeWindows.IsOpen(window))
        {
            report(new(index, "Окно осталось открытым", $"«{item.Name}»: окно не закрылось за 2 с. Возможно, требуется ответ в диалоге или приложение игнорирует закрытие. Принудительного завершения нет.", Warning: true));
            return 1;
        }
        report(new(index, "Окно закрыто", $"«{item.Name}»: окно закрыто или скрыто. Продолжение работы в трее зависит от настроек самой программы."));
        return 0;
    }

    private async Task<(bool Done, int Warnings)> ClickOkInWindowAsync(QueueItem item, int index, NativeWindows.WindowInfo window, CancellationToken cancellation)
    {
        var title = NativeWindows.GetWindowTitle(window.Handle);
        var isMonstro = title.Contains("MonstroNexus", StringComparison.OrdinalIgnoreCase);
        report(new(index, "Нажатие OK…", $"«{item.Name}»: окно «{title}» — ожидаем готовность и нажимаем OK"));
        await Task.Delay(isMonstro ? 1000 : 500, cancellation);
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!NativeWindows.IsOpen(window))
            {
                report(new(index, "Ожидание окна…", $"«{item.Name}»: промежуточное окно «{title}» закрылось, продолжаем поиск основного окна"));
                return (false, 0);
            }
            var (clicked, method) = await NativeWindows.ClickOkAsync(window, cancellation);
            if (clicked)
            {
                report(new(index, "OK нажато", $"«{item.Name}»: нажата кнопка OK ({method})"));
                if (!isMonstro) return (true, 0);

                // For MonstroNexus, verify the window reacted (closed or spawned FastExecuteScript confirm dialog).
                var reacted = await WaitForMonstroReactionAsync(item, index, window, cancellation);
                if (reacted || attempt >= 4) return (true, 0);
                report(new(index, "Повтор OK…", $"«{item.Name}»: окно ещё открыто, повторяем нажатие OK (попытка {attempt + 1})"));
            }
            await Task.Delay(600, cancellation);
        }
        report(new(index, "OK не найдено", $"«{item.Name}»: кнопка OK не найдена в окне «{title}». Проверьте права администратора и тип окна.", Warning: true));
        return (true, 1);
    }

    private async Task<bool> WaitForMonstroReactionAsync(QueueItem item, int index, NativeWindows.WindowInfo mainWindow, CancellationToken cancellation)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(2.0))
        {
            await Task.Delay(200, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (!NativeWindows.IsOpen(mainWindow)) return true;
            var popup = NativeWindows.VisibleWindows(includeOwned: true)
                .FirstOrDefault(w => w.ProcessId == mainWindow.ProcessId
                    && w.Handle != mainWindow.Handle
                    && !NativeWindows.IsLauncherProgressWindow(w));
            if (popup is null) continue;
            var popupTitle = NativeWindows.GetWindowTitle(popup.Handle);
            if (string.IsNullOrWhiteSpace(popupTitle)) continue;
            var (clicked, method) = await NativeWindows.ClickOkAsync(popup, cancellation);
            if (clicked)
                report(new(index, "OK подтверждено", $"«{item.Name}»: подтверждено дополнительное окно «{popupTitle}» ({method})"));
            return true;
        }
        return false;
    }

    private async Task<int> WatchWindowAsync(QueueItem item, int index, uint? processId, string target,
        HashSet<nint> before, ConcurrentDictionary<uint, int> processOwners, int seconds, CancellationToken cancellation)
    {
        try
        {
            var family = processId.HasValue ? new HashSet<uint> { processId.Value } : [];
            var timer = Stopwatch.StartNew();
            nint previous = 0;
            var stable = 0;
            var launcherLogged = false;
            var skippedHandles = new HashSet<nint>();
            var isMonstro = target.Contains("MonstroNexus", StringComparison.OrdinalIgnoreCase)
                || item.Name.Contains("Monstro", StringComparison.OrdinalIgnoreCase);
            while (timer.Elapsed.TotalSeconds < seconds)
            {
                cancellation.ThrowIfCancellationRequested();
                NativeWindows.ExpandProcessFamily(family);
                foreach (var pid in family) processOwners.TryAdd(pid, index);
                // An earlier window search must not take a later step's instance of the same executable.
                // Owned dialogs (e.g. Qt5 QDialog like MonstroNexus) have GW_OWNER != 0, so include them when looking for OK.
                var allWindows = NativeWindows.VisibleWindows(includeOwned: item.ClickOkAfterLaunch)
                    .Where(w => !skippedHandles.Contains(w.Handle))
                    .Where(w => !processOwners.TryGetValue(w.ProcessId, out var owner) || owner <= index).ToList();
                var windows = item.ClickOkAfterLaunch
                    ? allWindows.Where(w =>
                    {
                        if (!NativeWindows.IsLauncherProgressWindow(w)) return true;
                        if (!launcherLogged && (family.Contains(w.ProcessId) || NativeWindows.MatchesExecutable(w.ProcessId, target) || NativeWindows.MatchesDirectoryTree(w.ProcessId, target)))
                        {
                            launcherLogged = true;
                            report(new(index, "Ожидание загрузки", $"«{item.Name}»: обнаружено окно Launcher, ждём завершения загрузки…"));
                        }
                        return false;
                    }).ToList()
                    : allWindows;
                NativeWindows.WindowInfo? match = null;
                if (item.ClickOkAfterLaunch && isMonstro)
                {
                    // Accept any new visible window titled MonstroNexus(...) directly —
                    // BAS/Qt5 child processes may detach from the launcher tree or block MainModule reads.
                    match = windows.FirstOrDefault(w => !before.Contains(w.Handle)
                        && NativeWindows.GetWindowTitle(w.Handle).Contains("MonstroNexus", StringComparison.OrdinalIgnoreCase));
                    if (match is null)
                        windows = windows.Where(w => !string.IsNullOrWhiteSpace(NativeWindows.GetWindowTitle(w.Handle))).ToList();
                }
                match ??= windows.FirstOrDefault(w => !before.Contains(w.Handle) && family.Contains(w.ProcessId))
                    ?? windows.FirstOrDefault(w => !before.Contains(w.Handle) && NativeWindows.MatchesExecutable(w.ProcessId, target))
                    ?? (item.ClickOkAfterLaunch ? windows.FirstOrDefault(w => !before.Contains(w.Handle) && NativeWindows.MatchesDirectoryTree(w.ProcessId, target)) : null);
                // Single-instance applications may reuse an existing window instead of creating a new one.
                if (match is null && timer.Elapsed.TotalSeconds >= 2)
                    match = windows.FirstOrDefault(w => NativeWindows.MatchesExecutable(w.ProcessId, target));
                if (match is not null)
                {
                    stable = match.Handle == previous ? stable + 1 : 0;
                    previous = match.Handle;
                    if (stable >= 2)
                    {
                        var screen = string.IsNullOrEmpty(item.Monitor) ? null
                            : Screen.AllScreens.FirstOrDefault(s => s.DeviceName == item.Monitor);
                        var missing = item.Monitor.Length > 0 && screen is null;
                        if (missing) screen = Screen.PrimaryScreen;
                        var moved = await NativeWindows.PlaceAsync(match.Handle, screen, item.WindowMode, cancellation);
                        var reused = before.Contains(match.Handle);
                        var warningCount = 0;
                        var matchedTitle = NativeWindows.GetWindowTitle(match.Handle);
                        if (!moved)
                        {
                            report(new(index, "Окно не перенесено", $"«{item.Name}»: Windows не подтвердила перенос. Проверьте права администратора и полноэкранный режим.", Warning: true));
                            warningCount++;
                        }
                        else
                        {
                            var detail = screen is null ? $"окно найдено («{matchedTitle}»)" : $"окно на {MonitorChoice.LabelFor(screen.DeviceName)}";
                            if (missing) detail += "; выбранный монитор отключён — использован основной";
                            if (reused) detail += "; использовано уже открытое окно";
                            report(new(index, missing ? "Основной монитор" : "Готово", $"«{item.Name}»: {detail}", Warning: missing));
                            if (missing) warningCount++;
                        }
                        if (item.ClickOkAfterLaunch)
                        {
                            var (okDone, okWarnings) = await ClickOkInWindowAsync(item, index, match, cancellation);
                            warningCount += okWarnings;
                            if (!okDone)
                            {
                                skippedHandles.Add(match.Handle);
                                previous = 0;
                                stable = 0;
                                continue;
                            }
                        }
                        if (item.CloseWindowAfterLaunch)
                            warningCount += await CloseWindowAsync(item, index, match, cancellation);
                        return warningCount;
                    }
                }
                else { previous = 0; stable = 0; }
                await Task.Delay(350, cancellation);
            }
            var extra = "";
            if (item.ClickOkAfterLaunch)
            {
                var seen = NativeWindows.VisibleWindows(includeOwned: true)
                    .Where(w => !before.Contains(w.Handle))
                    .Select(w => $"«{NativeWindows.GetWindowTitle(w.Handle)}» (pid {w.ProcessId})")
                    .Where(s => s != "«»")
                    .Take(5)
                    .ToList();
                if (seen.Count > 0) extra = $" Новые окна: {string.Join(", ", seen)}.";
            }
            report(new(index, "Окно не найдено", $"«{item.Name}» запущена, но подходящее окно не найдено за {seconds} с.{extra} Перенос и закрытие пропущены. Увеличьте ожидание; Store-приложения и посредники могут не поддерживаться.", Warning: true));
            return 1;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            report(new(index, "Не удалось настроить окно", $"«{item.Name}»: {ex.Message}", Warning: true));
            return 1;
        }
    }
}
