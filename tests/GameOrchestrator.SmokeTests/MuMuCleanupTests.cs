using System.Diagnostics;
using System.Text.Json;
using GameOrchestrator.Events;
using GameOrchestrator.Models;
using GameOrchestrator.Services;

internal static class MuMuCleanupTests
{
    public static async Task RunAsync(Action<bool, string> assert)
    {
        var log = new LoggingService { FileLoggingEnabled = false };
        var fixture = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "GameOrchestrator-MuMuFixture-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(fixture);
        try
        {
            var root = Path.Combine(fixture, "MuMu");
            var hypervisor = Path.Combine(fixture, "Hypervisor", "MuMuVMMManage.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(hypervisor)!);
            await File.WriteAllTextAsync(hypervisor, "fixture only");
            Directory.CreateDirectory(Path.Combine(root, "shell"));
            await File.WriteAllTextAsync(Path.Combine(root, "shell", "MuMuManager.exe"), "fixture only");
            var vm = Path.Combine(root, "vms", "MuMuPlayer-12.0-0"); Directory.CreateDirectory(vm);
            var uuid = Guid.NewGuid();
            await File.WriteAllTextAsync(Path.Combine(vm, "MuMuPlayer-12.0-0.nemu"), $"<VirtualBox><Machine uuid='{{{uuid}}}'><Forwarding hostport='16384'/></Machine></VirtualBox>");
            var target = new MuMuTarget(root, "0", uuid, hypervisor);
            var platform = new FakeMuMuPlatform(target);
            var resolver = new MuMuTargetResolver();

            var maa = Path.Combine(fixture, "MAA"); Directory.CreateDirectory(Path.Combine(maa, "config"));
            var maaFile = Path.Combine(maa, "config", "gui.new.json");
            await File.WriteAllTextAsync(maaFile, JsonSerializer.Serialize(new
            {
                Current = "Selected", Configurations = new Dictionary<string, object>
                {
                    ["Selected"] = new { Gui = new { ConnectSettings = new { Config = "MuMuEmulator12", Address = "127.0.0.1:16384" }, StartUpSettings = new { EmulatorPath = Path.Combine(root, "shell", "MuMuPlayer.exe") } } }
                }
            }));
            var maaTask = new AutomationTaskConfig { ToolType = "MAA", ProgramPath = Path.Combine(maa, "MAA.exe") };
            assert(resolver.Resolve(maaTask, await platform.ProcessesAsync(default))?.VmId == uuid, "MAA 应从当前配置的 ADB 端口绑定具体 MuMu 虚拟机");
            maaTask.ToolType = "MMA";
            assert(resolver.Resolve(maaTask, await platform.ProcessesAsync(default))?.VmId == uuid, "MMA 别名应使用 MAA 的 MuMu 适配");
            maaTask.ToolType = "自定义任务"; maaTask.Name = "MAA";
            assert(resolver.Resolve(maaTask, await platform.ProcessesAsync(default)) is null, "不得仅凭任务名称对自定义任务执行 MuMu 清理");

            // 全球版 MuMu 12 的实例目录名为 MuMuPlayerGlobal-12.0-N，安装根目录名与国内版不同。
            var globalRoot = Path.Combine(fixture, "MuMuGlobal");
            Directory.CreateDirectory(Path.Combine(globalRoot, "shell"));
            await File.WriteAllTextAsync(Path.Combine(globalRoot, "shell", "MuMuManager.exe"), "fixture only");
            var globalVm = Path.Combine(globalRoot, "vms", "MuMuPlayerGlobal-12.0-1");
            Directory.CreateDirectory(globalVm);
            var globalVmId = Guid.NewGuid();
            await File.WriteAllTextAsync(Path.Combine(globalVm, "MuMuPlayerGlobal-12.0-1.nemu"),
                $"<VirtualBox><Machine uuid='{{{globalVmId}}}'><Forwarding hostport='16385'/></Machine></VirtualBox>");
            var globalMaa = Path.Combine(fixture, "MAAGlobal"); Directory.CreateDirectory(Path.Combine(globalMaa, "config"));
            await File.WriteAllTextAsync(Path.Combine(globalMaa, "config", "gui.new.json"), JsonSerializer.Serialize(new
            {
                Current = "Selected", Configurations = new Dictionary<string, object>
                {
                    ["Selected"] = new { Gui = new { ConnectSettings = new { Config = "MuMuEmulator12", Address = "127.0.0.1:16385" }, StartUpSettings = new { EmulatorPath = Path.Combine(globalRoot, "shell", "MuMuPlayer.exe") } } }
                }
            }));
            var globalTask = new AutomationTaskConfig { ToolType = "MAA", ProgramPath = Path.Combine(globalMaa, "MAA.exe") };
            var globalProcesses = new List<MuMuProcess>
            {
                new(42001, "MuMuVMMHeadless.exe", Path.Combine(Path.GetDirectoryName(hypervisor)!, "MuMuVMMHeadless.exe"), $"--startvm {globalVmId:D}", DateTimeOffset.UtcNow)
            };
            var globalTarget = resolver.Resolve(globalTask, globalProcesses);
            assert(globalTarget?.VmId == globalVmId && globalTarget.Index == "1", "MAA 应能绑定全球版 MuMu 12 实例（MuMuPlayerGlobal-12.0-N）");

            var mfa = Path.Combine(fixture, "MFA"); var instances = Path.Combine(mfa, "config", "instances"); Directory.CreateDirectory(instances);
            var settings = Path.Combine(mfa, "appsettings.json");
            await File.WriteAllTextAsync(settings, "{\"Instances.LastActiveName\":\"Selected\"}");
            await File.WriteAllTextAsync(Path.Combine(instances, "one.json"), JsonSerializer.Serialize(new
            {
                InstanceName = "Selected", AdbDevice = new { Name = "MuMu模拟器12", AdbSerial = "127.0.0.1:16385", Config = JsonSerializer.Serialize(new { extras = new { mumu = new { enable = true, index = 0, path = root } } }) }
            }));
            await File.WriteAllTextAsync(Path.Combine(instances, "other.json"), "{\"InstanceName\":\"Other\"}");
            var mfaTask = new AutomationTaskConfig { ToolType = "MFA", ProgramPath = Path.Combine(mfa, "MFAAvalonia.exe") };
            assert(resolver.Resolve(mfaTask, await platform.ProcessesAsync(default))?.VmId == uuid, "MFA 应读取当前实例和明确的 MuMu index，兼容16385连接");
            await File.WriteAllTextAsync(settings, "{}");
            var ambiguousRejected = false;
            try { resolver.Resolve(mfaTask, await platform.ProcessesAsync(default)); } catch (InvalidOperationException) { ambiguousRejected = true; }
            assert(ambiguousRejected, "MFA 多配置无法确定当前实例时必须拒绝猜测");

            var service = new MuMuCleanupService(log, platform);
            var closed = await service.CloseInstanceAsync(target, default);
            assert(closed.Success && !platform.TargetRunning && platform.SharedRunning, "正常关闭先退出目标虚拟机，不提前结束共用服务");
            var finished = await service.FinishCleanupAsync(target, default);
            assert(finished.Success && !platform.SharedRunning, "全部虚拟机退出后应清理任务前已存在的共用服务");
            assert(platform.Commands.Any(args => args.SequenceEqual(new[] { "control", "-v", "0", "shutdown" })), "正常关闭必须指定实例，不使用 all");

            platform = new(target) { ShutdownWorks = false, AcpiWorks = true };
            service = new(log, platform);
            assert((await service.CloseInstanceAsync(target, default)).Success && platform.Commands.Any(args => args.Last() == "acpipowerbutton"),
                "管理器假报成功但虚拟机仍运行时应使用 ACPI 并核实退出");

            platform = new(target) { ShutdownWorks = false, AcpiWorks = false, PowerOffWorks = false, OtherRunning = true };
            service = new(log, platform);
            assert((await service.CloseInstanceAsync(target, default)).Success && platform.Terminated.SequenceEqual(new[] { FakeMuMuPlatform.VmPid }), "兜底仅终止匹配目标 UUID 和完整路径的进程");
            assert((await service.FinishCleanupAsync(target, default)).Success && platform.OtherRunning && platform.SharedRunning, "其他实例运行时必须保留其他虚拟机及共用服务");

            platform = new(target) { ShutdownWorks = false, AcpiWorks = false, PowerOffWorks = true };
            service = new(log, platform);
            assert((await service.CloseInstanceAsync(target, default)).Success && platform.Terminated.Count == 0, "poweroff 成功并验证退出时不再强杀进程");

            platform = new(target) { ShutdownWorks = false, AcpiWorks = false, PowerOffWorks = false, KillAllowed = false };
            service = new(log, platform);
            assert(!(await service.CloseInstanceAsync(target, default)).Success && !(await service.FinishCleanupAsync(target, default)).Success,
                "关闭及精确清理都失败时不得报告清理完成");
            assert(platform.SharedRunning, "目标虚拟机未退出时不得清理辅助服务");

            platform = new(target) { TargetRunning = false, ListWorks = false, InfoWorks = false };
            service = new(log, platform);
            assert(!(await service.CloseInstanceAsync(target, default)).Success && platform.Terminated.Count == 0, "无法读取虚拟机状态时不得仅凭进程消失判定成功");
            platform = new(target) { TargetRunning = false, InvalidListOutput = true, InfoWorks = false };
            service = new(log, platform);
            assert(!(await service.CloseInstanceAsync(target, default)).Success, "控制工具返回零退出码但输出格式异常时不得判定虚拟机退出");

            // 全球版实例未必登记在 VirtualBox 全局列表：列表读不到时要退回查询 MuMuManager 的实例状态。
            platform = new(target) { TargetRunning = true, ListWorks = false, InfoWorks = true };
            service = new(log, platform);
            assert(platform.Commands.Count == 0, "前置断言：尚未调用控制工具");
            var fallbackClosed = await service.CloseInstanceAsync(target, default);
            assert(fallbackClosed.Success && !platform.TargetRunning, "VirtualBox 列表不可读时应按 MuMuManager 实例状态关闭并核实退出");
            assert(platform.Commands.Any(args => args.SequenceEqual(new[] { "info", "-v", "0" })), "状态回退必须查询当前实例而不是全部实例");
            assert(platform.Commands.Any(args => args.SequenceEqual(new[] { "control", "-v", "0", "shutdown" })), "关闭命令仍须按实例执行");

            platform = new(target) { TargetRunning = true, ListSuppressed = true, InfoWorks = false };
            service = new(log, platform);
            assert((await service.CloseInstanceAsync(target, default)).Success && !platform.TargetRunning, "全局列表为空且实例在运行时，仍应通过实例进程确认关闭");

            platform = new(target) { TargetRunning = false };
            service = new(log, platform);
            assert((await service.CloseInstanceAsync(target, default)).Success, "任务已经自行关闭虚拟机时清理应幂等");
            platform.TargetRunning = true;
            assert(!(await service.FinishCleanupAsync(target, default)).Success && platform.SharedRunning, "通用清理后虚拟机重新启动必须报告验证失败");

            platform = new(target) { TargetRunning = false, SharedPathOverride = Path.Combine(fixture, "OtherInstall", "MuMuPlayerService.exe") };
            service = new(log, platform);
            assert((await service.FinishCleanupAsync(target, default)).Success && platform.SharedRunning && platform.Terminated.Count == 0, "不得按进程名结束其他安装目录的辅助服务");

            platform = new(target) { TargetRunning = false, KillAllowed = false };
            service = new(log, platform);
            assert(!(await service.FinishCleanupAsync(target, default)).Success, "辅助服务身份无法确认或退出失败时必须报告失败");

            // Use only a short-lived cmd owned by this test; all MuMu operations remain fake.
            var cmd = Environment.GetEnvironmentVariable("ComSpec") ?? Path.Combine(Environment.SystemDirectory, "cmd.exe");
            if (File.Exists(cmd))
            {
                platform = new(target);
                var events = new TaskEventBus();
                events.Subscribe<TaskStartedEvent>(message => platform.RealTaskPid = message.Session.RootPid);
                var runner = new TaskRunnerService(new ProcessMonitorService(), new ProcessCleanupService(new ProcessMonitorService(), log), log, events,
                    mumu: new MuMuCleanupService(log, platform, new FixedResolver(target)),
                    existingInstances: ExistingInstanceTests.IgnoreExisting(log));
                var task = new AutomationTaskConfig { ToolType = "MFA", ProgramPath = cmd, Arguments = "/d /s /c \"ping.exe 127.0.0.1 -n 30 > nul\"", UseJobObject = false, CleanupWaitSeconds = 1, CleanupRetries = 1 };
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                var result = await runner.RunAsync(task, stop.Token);
                assert(result.Session.Status == TaskRunStatus.Stopped && result.Session.MuMuVmId == uuid, "手动停止流程应保留绑定的 MuMu 实例记录");
                assert(!platform.TargetRunning && !platform.SharedRunning && !platform.SharedStoppedBeforeTaskExit, "任务停止时先关虚拟机，再清理任务进程，最后结束共用服务");
                assert(result.Session.SnapshotTerminatedProcesses().Any(item => item.Method == "MuMuSharedService"), "MuMu 清理结果必须写入本次运行的终止记录");
            }
        }
        finally
        {
            var expectedParent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if (Path.GetDirectoryName(fixture) != expectedParent || !Path.GetFileName(fixture).StartsWith("GameOrchestrator-MuMuFixture-", StringComparison.Ordinal))
                throw new InvalidOperationException("Fixture cleanup path is outside the exact temp test scope");
            Directory.Delete(fixture, true);
        }
    }

    private sealed class FixedResolver(MuMuTarget target) : IMuMuTargetResolver
    {
        public MuMuTarget? Resolve(AutomationTaskConfig task, IReadOnlyList<MuMuProcess> processes) => target;
    }

    private sealed class FakeMuMuPlatform(MuMuTarget target) : IMuMuPlatform
    {
        public const int VmPid = 41001;
        public bool TargetRunning = true, OtherRunning, SharedRunning = true;
        public bool ShutdownWorks = true, AcpiWorks, PowerOffWorks, KillAllowed = true, ListWorks = true;
        public bool InvalidListOutput, ListSuppressed;
        public bool InfoWorks = true;
        public string? SharedPathOverride;
        public int RealTaskPid;
        public bool SharedStoppedBeforeTaskExit;
        public List<int> Terminated { get; } = [];
        public List<string[]> Commands { get; } = [];
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow.AddDays(-3);
        private readonly Guid _otherId = Guid.NewGuid();
        public Task<IReadOnlyList<MuMuProcess>> ProcessesAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var result = new List<MuMuProcess>();
            var executable = Path.Combine(Path.GetDirectoryName(target.Hypervisor)!, "MuMuVMMHeadless.exe");
            if (TargetRunning) result.Add(new(VmPid, "MuMuVMMHeadless.exe", executable, $"--startvm {target.VmId:D}", _start));
            if (OtherRunning) result.Add(new(41002, "MuMuVMMHeadless.exe", executable, $"--startvm {_otherId:D}", _start));
            if (SharedRunning) result.Add(new(51001, "MuMuPlayerService.exe", SharedPathOverride ?? Path.Combine(target.Root, "shell", "MuMuPlayerService.exe"), "service", _start));
            return Task.FromResult<IReadOnlyList<MuMuProcess>>(result);
        }
        public Task<MuMuCommandResult> CommandAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Commands.Add(arguments.ToArray());
            if (arguments.SequenceEqual(new[] { "list", "runningvms" }))
                return Task.FromResult(new MuMuCommandResult(ListWorks, InvalidListOutput ? "unexpected error"
                    : ListSuppressed ? ""
                    : ListWorks ? (TargetRunning ? $"\"VM\" {{{target.VmId:D}}}\n" : "") + (OtherRunning ? $"\"Other\" {{{_otherId:D}}}\n" : "") : "read error"));
            if (arguments.SequenceEqual(new[] { "info", "-v", target.Index }))
                return Task.FromResult(new MuMuCommandResult(InfoWorks, !InfoWorks ? "read error"
                    : TargetRunning ? "{\"index\":\"0\",\"error_code\":0,\"is_android_started\":true,\"is_process_started\":true}"
                    : "{\"index\":\"0\",\"error_code\":0,\"is_android_started\":false,\"is_process_started\":false}"));
            if (arguments.Last() == "shutdown" && ShutdownWorks) TargetRunning = false;
            if (arguments.Last() == "acpipowerbutton" && AcpiWorks) TargetRunning = false;
            if (arguments.Last() == "poweroff" && PowerOffWorks) TargetRunning = false;
            return Task.FromResult(new MuMuCommandResult(true, ""));
        }
        public Task<bool> TerminateAsync(MuMuProcess expected, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!KillAllowed) return Task.FromResult(false);
            Terminated.Add(expected.Pid);
            if (expected.Pid == VmPid) TargetRunning = false;
            if (expected.Pid == 51001)
            {
                if (RealTaskPid > 0)
                {
                    try { using var process = Process.GetProcessById(RealTaskPid); if (!process.HasExited) SharedStoppedBeforeTaskExit = true; }
                    catch (ArgumentException) { }
                }
                SharedRunning = false;
            }
            return Task.FromResult(true);
        }
        public Task DelayAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); return Task.CompletedTask; }
    }
}
