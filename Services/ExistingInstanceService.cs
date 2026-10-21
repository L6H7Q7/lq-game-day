using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using GameOrchestrator.Models;

namespace GameOrchestrator.Services;

public sealed record ExistingTaskProcess(int Pid, string? ExecutablePath);

public interface IExistingInstancePlatform
{
    IReadOnlyList<ExistingTaskProcess> Find(string processName);
    Task<bool> CloseAsync(ExistingTaskProcess process, CancellationToken token);
}

public sealed class ExistingInstanceService(LoggingService log, IExistingInstancePlatform? platform = null)
{
    private readonly IExistingInstancePlatform _platform = platform ?? new ExistingInstancePlatform();

    public async Task CloseBeforeLaunchAsync(AutomationTaskConfig task, CancellationToken token)
    {
        var path = Path.GetFullPath(task.ProgramPath);
        var name = Path.GetFileNameWithoutExtension(path);
        // Rescan after closing: launchers can respawn while their old instance exits.
        for (var attempt = 0; attempt <= 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var candidates = _platform.Find(name);
            if (candidates.Any(p => p.ExecutablePath is null))
                throw new InvalidOperationException($"无法核实同名程序 {name} 的路径，已取消启动；请退出该程序或检查权限");
            var matches = candidates.Where(p => string.Equals(p.ExecutablePath, path, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0) return;
            if (attempt == 3) throw new InvalidOperationException($"{task.Name} 旧实例仍在运行，已取消启动");
            foreach (var process in matches)
            {
                token.ThrowIfCancellationRequested();
                if (process.Pid == Environment.ProcessId)
                    throw new InvalidOperationException("任务程序指向当前 GameDayWork，无法关闭自身并重新启动");
                await log.WriteAsync(LogLevel.Info, $"{task.Name} 检测到旧实例，正在关闭 PID {process.Pid}：{path}");
                bool forced;
                try { forced = await _platform.CloseAsync(process, token); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { throw new InvalidOperationException($"{task.Name} 无法关闭旧实例 PID {process.Pid}，已取消启动：{ex.Message}", ex); }
                await log.WriteAsync(LogLevel.Info, $"{task.Name} 旧实例已退出，PID {process.Pid}，方式：{(forced ? "强制结束" : "正常关闭或已退出")}");
            }
        }
    }
}

public sealed class ExistingInstancePlatform : IExistingInstancePlatform
{
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(5);

    public IReadOnlyList<ExistingTaskProcess> Find(string processName)
    {
        var result = new List<ExistingTaskProcess>();
        foreach (var process in Process.GetProcessesByName(processName))
        using (process)
        {
            using var handle = OpenProcess(0x1000, false, process.Id); // Query limited information, including elevated instances.
            var path = handle.IsInvalid ? null : ReadPath(handle);
            if (path is null)
            {
                try { if (process.HasExited) continue; }
                catch (InvalidOperationException) { continue; }
            }
            result.Add(new(process.Id, path));
        }
        return result;
    }

    public async Task<bool> CloseAsync(ExistingTaskProcess expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Process process;
        try { process = Process.GetProcessById(expected.Pid); }
        catch (ArgumentException) { return false; }
        using (process)
        {
            if (process.HasExited) return false;
            // Retain the process handle and verify identity before any close/kill action.
            var actualPath = ReadPath(process.SafeHandle);
            if (actualPath is null || !string.Equals(actualPath, expected.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("无法核实旧实例身份，未执行关闭");
            token.ThrowIfCancellationRequested();
            if (process.CloseMainWindow() && await WaitAsync(process, token)) return false;
            token.ThrowIfCancellationRequested();
            if (process.HasExited) return false;
            // Only terminate this executable; old games/emulators are not part of the new session.
            process.Kill();
            if (!await WaitAsync(process, token)) throw new TimeoutException("强制结束后等待退出超时");
            return true;
        }
    }

    private static async Task<bool> WaitAsync(Process process, CancellationToken token)
    {
        try { await process.WaitForExitAsync(token).WaitAsync(ExitWait, token); return true; }
        catch (TimeoutException) { return process.HasExited; }
    }

    private static string? ReadPath(SafeProcessHandle handle)
    {
        var buffer = new StringBuilder(32768);
        var size = buffer.Capacity;
        return QueryFullProcessImageName(handle, 0, buffer, ref size) ? Path.GetFullPath(buffer.ToString()) : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);
}
