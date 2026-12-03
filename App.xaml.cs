using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;

namespace FactoryST;

public partial class App : Application
{
    public static List<PlcHardwareProfile> CachedPresets { get; private set; } = [];
    public static string? CachedLatestScenePath { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var splash = new SplashWindow();
        splash.Show();

        var sw = Stopwatch.StartNew();
        const int minSplashDurationMs = 3000;

        // Stage 1: Compile XSHD syntax highlighting rules
        splash.UpdateProgress(12, "Loading ST syntax highlighting...");
        await Task.Run(() => StLanguageAssets.LoadSyntaxHighlighting());
        await WaitUntilElapsedAsync(sw, 650);

        // Stage 2: JIT warm-up for IEC 61131-3 Lexer, Parser & IntelliSense dictionary
        splash.UpdateProgress(38, "Pre-compiling IEC 61131-3 parser & IntelliSense...");
        await Task.Run(() =>
        {
            StCompiler.WarmUp();
            StLanguageAssets.WarmUpCompletions();
        });
        await WaitUntilElapsedAsync(sw, 1450);

        // Stage 3: Load PLC hardware profiles & scan Factory I/O scenes directory
        splash.UpdateProgress(65, "Loading PLC hardware profiles & Factory I/O scenes...");
        await Task.Run(() =>
        {
            CachedPresets = PlcHardwareProfile.GetPresets();
            CachedLatestScenePath = FactoryIoSync.GetLatestSceneFile();
        });
        await WaitUntilElapsedAsync(sw, 2200);

        splash.UpdateProgress(76, "Checking for updates...");
        bool updateStarted = await UpdateChecker.CheckAndStartInstallerAsync(
            status => splash.UpdateProgress(76, status));
        if (updateStarted)
        {
            splash.Close();
            Shutdown();
            return;
        }

        // Stage 4: Construct MainWindow off-screen with pre-warmed caches
        splash.UpdateProgress(86, "Initializing SoftPLC runtime & workspace...");
        var mainWindow = new MainWindow();

        // If launched by double-clicking a .fstproj or .st file in Windows Explorer, open it
        if (e.Args.Length > 0 && File.Exists(e.Args[0]))
        {
            mainWindow.LoadProjectFromFile(e.Args[0]);
        }

        // Stage 5: Smoothly finish remaining time up to minimum 3.0 seconds
        while (sw.ElapsedMilliseconds < minSplashDurationMs)
        {
            double remainingRatio = (double)sw.ElapsedMilliseconds / minSplashDurationMs;
            double barPct = 86 + (13 * Math.Clamp((remainingRatio - 0.73) / 0.27, 0, 1));
            splash.UpdateProgress(barPct, "Starting FactoryST Studio...");
            await Task.Delay(25);
        }

        splash.UpdateProgress(100, "Ready!");
        await Task.Delay(120);

        MainWindow = mainWindow;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        mainWindow.Show();
        splash.Close();
    }

    private static async Task WaitUntilElapsedAsync(Stopwatch sw, long targetMs)
    {
        long remaining = targetMs - sw.ElapsedMilliseconds;
        if (remaining > 0)
            await Task.Delay((int)remaining);
    }
}