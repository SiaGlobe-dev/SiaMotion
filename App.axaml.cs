/* MIT License · Copyright (c) 2026 Elena Me · SiaMotion (SiaGlobe, SiaPLC) · Source: https://siaplc.ru · MANIFEST-CODE-MIT */
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using SiaGlobe.UI.Kit;
using SiaGlobe.UI.Kit.Composition;
using SiaMotion.Services;

namespace SiaMotion;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            string baseDir = AppContext.BaseDirectory;
            Localizer.Instance.Initialize(Path.Combine(baseDir, "lang"));

            Assembly assembly = Assembly.GetExecutingAssembly();
            string manifestResource = assembly.GetManifestResourceNames()
                .Single(n => n.EndsWith("ui.manifest.json", StringComparison.Ordinal));
            string manifestJson;
            using (Stream manifest = assembly.GetManifestResourceStream(manifestResource)
                                      ?? throw new InvalidOperationException("ui.manifest.json не встроен в SiaMotion"))
            using (var reader = new StreamReader(manifest, Encoding.UTF8))
                manifestJson = reader.ReadToEnd();

            var host = new MotionProgramHost();
            SiaUiRuntime runtime = SiaUiBootstrap.Use(SiaManifestLoader.Load(manifestJson), host,
                Path.Combine(baseDir, "ui.json"), Path.Combine(baseDir, "config.json"));
            runtime.ApplyToApplication();

            var main = new MainWindow(runtime);
            host.UpdateCheckHandler = main.CheckUpdatesFromHeader;
            host.CommandCountProvider = () => main.CommandCount;
            desktop.MainWindow = main;

            if (Array.Exists(Environment.GetCommandLineArgs(), argument =>
                    argument.Equals("--settings", StringComparison.OrdinalIgnoreCase)))
            {
                main.Opened += (_, _) => Dispatcher.UIThread.Post(main.ShowSettings, DispatcherPriority.Background);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
