using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using PsDoctor.App.Views;
using System.Runtime.Versioning;

namespace PsDoctor.App;

[SupportedOSPlatform("windows")]
public sealed partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var window = new MainWindow();
            // Главное окно время жизни показывает на старте; автозапуск с --tray оставляет только значок — окно откроет трей.
            if (desktop.Args?.Contains(Program.TrayKey) != true)
            {
                desktop.MainWindow = window;
            }
            // Ошибка одного действия не роняет Doctor: трей живёт, строка ошибки — в app-errors.jsonl для инженера.
            Dispatcher.UIThread.UnhandledException += (_, args) =>
            {
                AppErrors.Write(args.Exception, "ui", handled: true);
                args.Handled = true;
                window.ReportUnexpected();
            };
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                AppErrors.Write(args.ExceptionObject as Exception, "domain", handled: false);
            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                AppErrors.Write(args.Exception, "task", handled: true);
                args.SetObserved();
            };
            window.Closing += (_, args) =>
            {
                if (args.CloseReason == WindowCloseReason.WindowClosing)
                {
                    args.Cancel = true;
                    window.Hide();
                }
            };

            using var iconStream = AssetLoader.Open(new Uri("avares://PsDoctor.App/Assets/doctor-tray.ico"));
            var menu = new NativeMenu();
            var status = new NativeMenuItem("Состояние ProShow");
            status.IsEnabled = false;
            menu.Add(status);
            var open = new NativeMenuItem("Открыть Doctor");
            open.Click += (_, _) => ShowWindow(window);
            menu.Add(open);
            var project = new NativeMenuItem("Открыть проект…");
            project.Click += async (_, _) => { ShowWindow(window); await window.OpenProjectAsync(); };
            menu.Add(project);
            var problem = new NativeMenuItem("Решить проблему");
            problem.Click += async (_, _) => { ShowWindow(window); await window.ShowProblemAsync(); };
            menu.Add(problem);
            var settings = new NativeMenuItem("Настройки пока недоступны");
            settings.IsEnabled = false;
            menu.Add(settings);
            var quit = new NativeMenuItem("Выход");
            quit.Click += async (_, _) =>
            {
                // Сеанс, брошенный открытым, не дал бы следующему запуску Doctor подключиться. Молчащий Observer выход не держит.
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await window.FinishObservationAsync(limit.Token);
                desktop.Shutdown();
            };
            menu.Add(quit);
            var tray = new TrayIcon
            {
                Icon = new WindowIcon(iconStream),
                ToolTipText = "Doctor для ProShow",
                Menu = menu,
                IsVisible = true,
            };
            tray.Clicked += (_, _) => ShowWindow(window);
            SingleInstance.Listen(() => Dispatcher.UIThread.Post(() => ShowWindow(window)));
            // Раз в 5 с — проба ProShow: по ней статус говорит «ProShow не отвечает», а мастер знает, сколько длится зависание.
            var statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            statusTimer.Tick += async (_, _) =>
            {
                await window.ProbeAsync();
                window.WatchEpisodes();
                window.RefreshStatus();
                status.Header = window.TrayStatus;
            };
            statusTimer.Start();
            status.Header = window.TrayStatus;
            // Раз в минуту и сразу при старте — место на несъёмных дисках (Э6.7): App смотрит сам, без наблюдателя.
            async Task CheckDisksAsync()
            {
                await window.CheckDisksAsync();
                status.Header = window.TrayStatus;
            }
            var diskTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            diskTimer.Tick += async (_, _) => await CheckDisksAsync();
            diskTimer.Start();
            Dispatcher.UIThread.Post(async () => await CheckDisksAsync());
            desktop.Exit += (_, _) => { statusTimer.Stop(); diskTimer.Stop(); tray.Dispose(); };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void ShowWindow(MainWindow window)
    {
        window.Show();
        window.WindowState = WindowState.Normal;
        window.Activate();
        window.RefreshStatus();
    }
}
