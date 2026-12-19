using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ReactiveUI.Avalonia;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using Serilog;
using Velopack;
using Velopack.Logging;

namespace OpenUtau.App {
    public class Program {
        // Initialization code. Don't use any Avalonia, third-party APIs or any
        // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
        // yet and stuff might break.
        [STAThread]
        public static void Main(string[] args) {
            // Must be first: Velopack install/update/uninstall hooks exit inside Run().
            // FastCallback + association APIs are Windows-only (CA1416); lambdas are not
            // covered by an outer IsWindows() guard, so registration lives in a
            // [SupportedOSPlatform("windows")] helper.
            var velopack = VelopackApp.Build()
                .SetLogger(new SerilogVelopackLogger());
            if (OperatingSystem.IsWindows()) {
                velopack = WithWindowsUstxAssociationHooks(velopack);
            }
            velopack.Run();

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            InitLogging();
            OpenUtau.Core.Util.CrashReport.InstallNativeHandlers();
            OpenUtau.Core.Util.CrashReport.CheckPreviousOnnxAttempt();
            UnhandledExceptionGuard.InstallEarly();
            string processName = Process.GetCurrentProcess().ProcessName;
            if (processName != "dotnet") {
                var exists = Process.GetProcessesByName(processName).Count() > 1;
                if (exists) {
                    Log.Information($"Process {processName} already open. Exiting.");
                    return;
                }
            }
            Log.Information($"{Environment.OSVersion}");
            Log.Information($"{RuntimeInformation.OSDescription} " +
                $"{RuntimeInformation.OSArchitecture} " +
                $"{RuntimeInformation.ProcessArchitecture}");
            Log.Information($"OpenUtau Lunai v{Assembly.GetEntryAssembly()?.GetName().Version} " +
                $"{RuntimeInformation.RuntimeIdentifier}");
            Log.Information($"Installed = {PathManager.Inst.IsInstalled}");
            Log.Information($"Data path = {PathManager.Inst.DataPath}");
            Log.Information($"Legacy data path = {PathManager.Inst.LegacyDataPath}");
            Log.Information($"Singers path = {PathManager.Inst.SingersPath}");
            Log.Information($"Cache path = {PathManager.Inst.CachePath}");
            Log.Information($"System encoding = {Encoding.GetEncoding(0)?.WebName ?? "null"}");
            // Refresh .ustx association for already-installed builds (hooks only run on
            // install/update/uninstall). Idempotent; no-ops off Windows / under dotnet run.
            if (OperatingSystem.IsWindows()) {
                WindowsUstxAssociation.Install();
            }
            OpenUtau.Core.Util.InstallLayoutCleanup.Run();
            try {
                Run(args);
                Log.Information($"Exiting.");
            } catch (Exception e) {
                Log.Fatal(e, "Application terminated unexpectedly");
                UnhandledExceptionGuard.ReportFatal(e);
            } finally {
                if (!OS.IsMacOS()) {
                    NetMQ.NetMQConfig.Cleanup(/*block=*/false);
                    // Cleanup() hangs on macOS https://github.com/zeromq/netmq/issues/1018
                }
            }
            Log.Information($"Exited.");
        }

        [SupportedOSPlatform("windows")]
        static VelopackApp WithWindowsUstxAssociationHooks(VelopackApp app) {
            return app
                .OnAfterInstallFastCallback(_ => WindowsUstxAssociation.Install())
                .OnAfterUpdateFastCallback(_ => WindowsUstxAssociation.Install())
                .OnBeforeUninstallFastCallback(_ => WindowsUstxAssociation.Uninstall());
        }

        // Avalonia configuration, don't remove; also used by visual designer.
        public static AppBuilder BuildAvaloniaApp() {
            FontManagerOptions fontOptions = new();
            if (OS.IsLinux()) {
                using Process process = Process.Start(new ProcessStartInfo("fc-match")
                {
                    ArgumentList = { "-f", "%{family}" },
                    RedirectStandardOutput = true
                })!;
                process.WaitForExit();

                string fontFamily = process.StandardOutput.ReadToEnd();
                if (!string.IsNullOrEmpty(fontFamily)) {
                    string [] fontFamilies = fontFamily.Split(',');
                    fontOptions.DefaultFamilyName = fontFamilies[0];
                }
            } else if (OS.IsMacOS()) {
                //To avoid text display corruption, specify Hiragino Sans font first.
                //Due to the specification of AvaloniaUI, this only affects when the language is set to Japanese.
                fontOptions.DefaultFamilyName = "Hiragino Sans, Segoe UI, San Francisco, Helvetica Neue";
            }
            var builder = AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .LogToTrace()
                .UseReactiveUI(_ => { })
                .With(fontOptions)
                .With(new SkiaOptions {
                    MaxGpuResourceSizeBytes = 256 * 1024 * 1024 // 256 MB (upstream #2410)
                });
            if (OS.IsLinux() && Core.Util.Preferences.Default.UseWayland) {
                builder = builder.UseWaylandWithFallback();
            }
            return builder.With(new X11PlatformOptions { EnableIme = true });
        }

        public static void Run(string[] args)
            => BuildAvaloniaApp()
                .StartWithClassicDesktopLifetime(
                    args, ShutdownMode.OnMainWindowClose);

        public static void InitLogging() {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .WriteTo.Debug()
                .WriteTo.Logger(lc => lc
                    .MinimumLevel.Information()
                    .WriteTo.File(PathManager.Inst.LogFilePath, rollingInterval: RollingInterval.Day, encoding: Encoding.UTF8))
                .WriteTo.Logger(lc => lc
                    .MinimumLevel.ControlledBy(DeveloperViewModel.Sink.Inst.LevelSwitch)
                    .WriteTo.Sink(DeveloperViewModel.Sink.Inst))
                .CreateLogger();
            Log.Information("Logging initialized.");
        }

        /// <summary>Routes Velopack diagnostics to Serilog when available, else Debug.</summary>
        sealed class SerilogVelopackLogger : IVelopackLogger {
            public void Log(VelopackLogLevel level, string? message, Exception? exception) {
                message ??= string.Empty;
                if (Serilog.Log.Logger == null) {
                    System.Diagnostics.Debug.WriteLine($"[Velopack:{level}] {message}");
                    return;
                }
                switch (level) {
                    case VelopackLogLevel.Trace:
                    case VelopackLogLevel.Debug:
                        Serilog.Log.Debug(exception, "[Velopack] {Message}", message);
                        break;
                    case VelopackLogLevel.Information:
                        Serilog.Log.Information(exception, "[Velopack] {Message}", message);
                        break;
                    case VelopackLogLevel.Warning:
                        Serilog.Log.Warning(exception, "[Velopack] {Message}", message);
                        break;
                    case VelopackLogLevel.Error:
                    case VelopackLogLevel.Critical:
                        Serilog.Log.Error(exception, "[Velopack] {Message}", message);
                        break;
                    default:
                        Serilog.Log.Information(exception, "[Velopack] {Message}", message);
                        break;
                }
            }
        }
    }
}
