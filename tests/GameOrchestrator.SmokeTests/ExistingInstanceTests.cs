using System.Diagnostics;
using GameOrchestrator.Events;
using GameOrchestrator.Models;
using GameOrchestrator.Services;

internal static class ExistingInstanceTests
{
    // Other smoke tests launch cmd.exe: don't touch unrelated user command windows.
    public static ExistingInstanceService IgnoreExisting(LoggingService log) => new(log, new FakePlatform());

    public static async Task RunAsync(Action<bool, string> assert)
    {
        var log = new LoggingService { FileLoggingEnabled = false };
        var task = new AutomationTaskConfig { Name = "旧实例测试", ProgramPath = @"D:\Fixture\tool.exe" };
        var fake = new FakePlatform();
        fake.Processes.Add(new(11, task.ProgramPath));
        fake.Processes.Add(new(12, task.ProgramPath));
        fake.Processes.Add(new(13, @"D:\Other\tool.exe"));
        await new ExistingInstanceService(log, fake).CloseBeforeLaunchAsync(task, default);
        assert(fake.Closed.SequenceEqual([11, 12]) && fake.Processes.Single().Pid == 13,
            "启动前应关闭全部同路径实例，并保留其他目录的同名程序");

        fake = new FakePlatform();
        fake.Processes.Add(new(14, null));
        try { await new ExistingInstanceService(log, fake).CloseBeforeLaunchAsync(task, default); assert(false, "路径不可读应阻止启动"); }
        catch (InvalidOperationException) { assert(fake.Closed.Count == 0, "路径不可读时不得按名称结束进程"); }

        fake = new FakePlatform { Respawn = true };
        fake.Processes.Add(new(15, task.ProgramPath));
        try { await new ExistingInstanceService(log, fake).CloseBeforeLaunchAsync(task, default); assert(false, "旧实例持续重生应报错"); }
        catch (InvalidOperationException) { assert(fake.Closed.Count == 3, "重生旧实例应有限重试并停止"); }

        var fixture = Path.Combine(Path.GetTempPath(), "GDW-Existing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        try
        {
            var executable = Path.Combine(fixture, "GDWInstanceFixture.exe");
            var otherDirectory = Path.Combine(fixture, "other");
            Directory.CreateDirectory(otherDirectory);
            var otherExecutable = Path.Combine(otherDirectory, Path.GetFileName(executable));
            File.Copy(Environment.GetEnvironmentVariable("ComSpec")!, executable);
            File.Copy(executable, otherExecutable);
            task.ProgramPath = executable;
            task.Arguments = "/d /c exit 0";
            task.UseJobObject = false;
            task.CleanupWaitSeconds = 0;
            task.CompletionMode = CompletionDetectionMode.MainProcessExit;
            var events = new TaskEventBus();
            var starts = 0;
            events.Subscribe<TaskStartedEvent>(_ => starts++);
            var monitor = new ProcessMonitorService();

            fake = new FakePlatform { FailClose = true };
            fake.Processes.Add(new(16, executable));
            var runner = new TaskRunnerService(monitor, new ProcessCleanupService(monitor, log), log, events,
                existingInstances: new ExistingInstanceService(log, fake));
            var failed = await runner.RunAsync(task, default);
            assert(!failed.Success && failed.Session.RootPid == 0 && starts == 0 && failed.Error!.Contains("无法关闭旧实例"),
                "旧实例关闭失败必须报告失败且不得启动新进程");

            using var cancelled = new CancellationTokenSource();
            fake = new FakePlatform { OnClose = cancelled.Cancel };
            fake.Processes.Add(new(17, executable));
            runner = new TaskRunnerService(monitor, new ProcessCleanupService(monitor, log), log, events,
                existingInstances: new ExistingInstanceService(log, fake));
            var stopped = await runner.RunAsync(task, cancelled.Token);
            assert(stopped.Session.Status == TaskRunStatus.Stopped && stopped.Session.RootPid == 0 && starts == 0,
                "关闭旧实例期间取消必须停止，不得继续启动");

            using var old = StartWaiting(executable);
            using var other = StartWaiting(otherExecutable);
            try
            {
                assert(!old.HasExited && !other.HasExited, "测试旧实例应保持运行");
                var closedBeforeStart = false;
                events.Subscribe<TaskStartedEvent>(_ => closedBeforeStart = old.HasExited && !other.HasExited);
                runner = new TaskRunnerService(monitor, new ProcessCleanupService(monitor, log), log, events);
                var result = await runner.RunAsync(task, default);
                assert(result.Success && closedBeforeStart && starts == 1 && !other.HasExited,
                    "真实测试必须先关闭同路径旧实例，再启动新进程，保留其他目录同名进程");
            }
            finally
            {
                foreach (var process in new[] { old, other })
                    if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
            }
        }
        finally
        {
            // Windows may release an exited executable's image mapping slightly later.
            for (var attempt = 0; ; attempt++)
            {
                try { Directory.Delete(fixture, true); break; }
                catch (UnauthorizedAccessException) when (attempt < 20) { await Task.Delay(100); }
                catch (IOException) when (attempt < 20) { await Task.Delay(100); }
            }
        }
    }

    private static Process StartWaiting(string path) => Process.Start(new ProcessStartInfo(path, "/d /q")
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
        RedirectStandardOutput = true, RedirectStandardError = true
    })!;

    private sealed class FakePlatform : IExistingInstancePlatform
    {
        public List<ExistingTaskProcess> Processes { get; } = [];
        public List<int> Closed { get; } = [];
        public bool FailClose { get; init; }
        public bool Respawn { get; init; }
        public Action? OnClose { get; init; }
        public IReadOnlyList<ExistingTaskProcess> Find(string name) => Processes.ToList();
        public Task<bool> CloseAsync(ExistingTaskProcess process, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (FailClose) throw new UnauthorizedAccessException("测试权限拒绝");
            Closed.Add(process.Pid);
            Processes.Remove(process);
            if (Respawn) Processes.Add(process with { Pid = process.Pid + 1 });
            OnClose?.Invoke();
            return Task.FromResult(false);
        }
    }
}
