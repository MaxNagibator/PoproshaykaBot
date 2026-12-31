using System.IO;
using System.Runtime.Loader;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using KeepShell.Testing;
using KeepShell.ViewModels;
using PoproshaykaBot.Responsiveness;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Bug", "S3903", Justification = ".NET загружает тип StartupHook по полному имени без пространства имён.")]
public static class StartupHook
{
    public static void Initialize()
    {
        var result = RequiredEnvironment("POPROSHAYKA_RESPONSIVENESS_RESULT");
        var assembly = RequiredEnvironment("POPROSHAYKA_RESPONSIVENESS_TESTING");
        bool started = false;
        AssemblyLoadContext.Default.LoadFromAssemblyPath(assembly);
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnLoaded));

        void OnLoaded(object sender, RoutedEventArgs args)
        {
            if (started || sender is not Window window || window.GetType().FullName != "PoproshaykaBot.Wpf.Views.MainWindow") return;
            started = true;
            try
            {
                if (!Environment.GetCommandLineArgs().Contains("--ui-smoke"))
                    throw new InvalidOperationException("Для проверки требуется запуск с синтетическим профилем.");
                var mode = RequiredEnvironment("POPROSHAYKA_RESPONSIVENESS_MODE");
                var monitor = Environment.GetEnvironmentVariable("POPROSHAYKA_RESPONSIVENESS_MONITOR");
                var guard = new VisibleWindow(window, mode == "resize" ? 1519 : 970, mode == "resize" ? 900 : 1050, monitor);
                window.ContentRendered += OnRendered;
                window.Closed += (_, _) => guard.Dispose();

                async void OnRendered(object? sender, EventArgs eventArgs)
                {
                    window.ContentRendered -= OnRendered;
                    await Run(window, guard, mode);
                }
            }
            catch (Exception exception) { Refuse(exception); }
        }

        async Task Run(Window window, VisibleWindow guard, string mode)
        {
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await Task.Delay(1300);
                guard.Start();
                CheckSize(window, mode == "resize" ? 1440 : 970, mode == "resize" ? 900 : 1050);
                if (RenderOptions.ProcessRenderMode != System.Windows.Interop.RenderMode.Default ||
                    guard.RenderMode != System.Windows.Interop.RenderMode.Default)
                    throw new InvalidOperationException("Для проверки нужен штатный режим отрисовки WPF.");
                if (Math.Abs(KeepShell.Bootstrap.FontScaleManager.Current - 1) > 0.001 ||
                    KeepShell.Bootstrap.ThemeManager.Current?.Key != KeepShell.Bootstrap.ThemeManager.DefaultLight.Key)
                    throw new InvalidOperationException("Для проверки нужны светлая тема и масштаб шрифта приложения 100 %.");

                var selected = (ShellViewModelBase)window.DataContext;
                if (selected.Selected?.Key != "overview")
                    throw new InvalidOperationException("Приложение должно начать с «Обзора».");
                var samples = mode == "resize"
                    ? await Resize(window, selected, guard)
                    : await Walk(window, selected, guard, mode);

                // Дайте сообщению о неудачном Present дойти до оконного потока.
                await Task.Delay(150);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                guard.Check();
                Save(result, new
                {
                    Status = "ok", Mode = mode, Samples = samples,
                    Dpi = VisualTreeHelper.GetDpi(window).PixelsPerInchX,
                    WpfTier = RenderCapability.Tier >> 16,
                    WorkArea = guard.WorkArea,
                    WpfRuntime = typeof(CompositionTarget).Assembly
                        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion,
                });
                window.Close();
            }
            catch (Exception exception) { Refuse(exception); }
        }

        void Refuse(Exception exception)
        {
            Save(result, new { Status = "refused", Message = exception.Message });
            _ = Application.Current.Dispatcher.InvokeAsync(() => Application.Current.Shutdown(2), DispatcherPriority.Send);
        }
    }

    private static async Task<IReadOnlyList<Measurement>> Walk(Window window, ShellViewModelBase shell,
        VisibleWindow guard, string mode)
    {
        var route = RequiredEnvironment("POPROSHAYKA_RESPONSIVENESS_ROUTE").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var samples = new List<Measurement>();
        foreach (var page in route)
        {
            guard.Check();
            var navigationItem = shell.Sections.Single(item => item.Key == page);
            var result = await DispatcherTiming.MeasureAsync(window.Dispatcher, _ =>
            {
                shell.SelectCommand.Execute(navigationItem);
                return Task.CompletedTask;
            }, enqueueAfterHandler: true, operation: page);

            guard.Check();
            if (shell.Selected != navigationItem)
                throw new InvalidOperationException("Оболочка открыла другую страницу.");
            CheckPopulation(window, page, mode == "heavy");
            samples.Add(new(page, 1, window.ActualWidth, result.InputMs, result.HandlerMs));
            await Task.Delay(130);
        }
        return samples;
    }

    private static async Task<IReadOnlyList<Measurement>> Resize(Window window, ShellViewModelBase shell,
        VisibleWindow guard)
    {
        var navigationItem = shell.Sections.Single(item => item.Key == "streams");
        shell.SelectCommand.Execute(navigationItem);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Task.Delay(350);
        CheckPopulation(window, "streams", heavy: false);

        var samples = new List<Measurement>();
        for (int cycle = 1; cycle <= 24; cycle++)
        {
            foreach (var (before, width) in new[] { (1440d, 1519d), (1519d, 1440d) })
            {
                guard.Check();
                CheckSize(window, before, 900);
                var result = await DispatcherTiming.MeasureAsync(window.Dispatcher, _ =>
                {
                    window.SetCurrentValue(Window.WidthProperty, width);
                    return Task.CompletedTask;
                }, enqueueAfterHandler: true, operation: "streams");

                guard.Check();
                CheckSize(window, width, 900);
                if (shell.Selected != navigationItem)
                    throw new InvalidOperationException("Во время изменения ширины другая страница вышла на передний план.");
                samples.Add(new("streams", cycle, width, result.InputMs, result.HandlerMs));
                await Task.Delay(35);
            }
        }
        return samples;
    }

    internal static void CheckSize(Window window, double width, double height)
    {
        if (Math.Abs(window.ActualWidth - width) > 0.75 || Math.Abs(window.ActualHeight - height) > 0.75)
            throw new InvalidOperationException($"Окно должно иметь размер {width}×{height} DIP. Проверьте масштаб и свободное место на мониторе.");
    }

    private static void CheckPopulation(Window window, string page, bool heavy)
    {
        var check = page switch
        {
            "users" => ("RatingList", heavy ? 6500 : 471),
            "streams" => ("SessionsList", heavy ? 386 : 269),
            _ => (string.Empty, 0)
        };
        if (check.Item2 != 0 && FindList(window, check.Item1)?.Items.Count != check.Item2)
            throw new InvalidOperationException($"Синтетический профиль не загрузился полностью. В списке {check.Item1} ожидается {check.Item2} записей.");
    }

    private static ListBox? FindList(DependencyObject node, string name)
    {
        if (node is UIElement { IsVisible: false }) return null;
        if (node is ListBox list && list.Name == name) return list;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
        {
            var found = FindList(VisualTreeHelper.GetChild(node, index), name);
            if (found is not null) return found;
        }
        return null;
    }

    private static string RequiredEnvironment(string name) =>
        Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"Отсутствует параметр измерения {name}.");

    private static void Save(string path, object payload)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(payload));
        File.Move(temporary, path, overwrite: true);
    }

    private sealed record Measurement(string Page, int Cycle, double WidthDip, double InputMs, double HandlerMs);
}
