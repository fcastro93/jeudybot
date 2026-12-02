using System.Windows;
using System.Windows.Threading;
using Acta.Core;

namespace Acta.App;

public partial class App : Application
{
    public const string ShowEventName = @"Local\Acta.App.Mostrar";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    public ActaServices? Services { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        var culture = new System.Globalization.CultureInfo("es-ES");
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentCulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(System.Windows.Markup.XmlLanguage.GetLanguage("es-ES")));
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        DispatcherUnhandledException += OnUnhandled;

        // Modo de desarrollo: «Acta.exe --capturas <carpeta>» guarda una imagen de cada pantalla y sale.
        var captureIndex = Array.IndexOf(e.Args, "--capturas");
        if (captureIndex >= 0 && captureIndex + 1 < e.Args.Length)
        {
            Services = new ActaServices();
            _ = DevCapture.RunAsync(this, Services, e.Args[captureIndex + 1]);
            return;
        }

        // «Acta.exe --demo»: datos ficticios del repositorio en una carpeta aparte (no toca los datos reales).
        var demo = e.Args.Contains("--demo");

        _mutex = new Mutex(true, ActaServices.AppMutexName, out var first);
        if (!first)
        {
            // Ya hay una ventana abierta: se le pide que se muestre y esta instancia termina.
            try { if (EventWaitHandle.TryOpenExisting(ShowEventName, out var existing)) { existing.Set(); existing.Dispose(); } } catch { }
            _mutex.Dispose();
            _mutex = null;
            Shutdown();
            return;
        }
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        Services = new ActaServices(demo ? DemoSeeder.DemoRoot() : null);
        if (demo)
        {
            var examples = DemoSeeder.FindExamples();
            if (examples is null) Dialogs.Error(null, "El modo de demostración necesita la carpeta «ejemplos» del repositorio (se ejecuta desde el código fuente).");
            else DemoSeeder.SeedAsync(Services, examples).GetAwaiter().GetResult();
        }
        Log.Info($"Acta {typeof(App).Assembly.GetName().Version} iniciada. Datos en {Services.Paths.Root}");
        Services.Chat.FailOrphans();

        if (!Services.Settings.Current.SetupCompleted)
        {
            var setup = new SetupWindow(Services);
            if (setup.ShowDialog() != true) { Shutdown(); return; }
        }

        var main = new MainWindow(Services);
        MainWindow = main;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        main.Show();

        var showEvent = _showEvent;
        var listener = new Thread(() =>
        {
            try { while (showEvent.WaitOne()) Dispatcher.BeginInvoke(main.BringToFront); }
            catch (ObjectDisposedException) { }
            catch (AbandonedMutexException) { }
        }) { IsBackground = true, Name = "Acta.Mostrar" };
        listener.Start();
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Error no controlado en la interfaz", e.Exception);
        e.Handled = true;
        Dialogs.Error(null, "Ocurrió un error inesperado: " + e.Exception.Message + "\n\nEl detalle quedó en la carpeta de registros de Acta.");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { Services?.Dispose(); } catch (Exception ex) { Log.Warn("Al cerrar: " + ex.Message); }
        _showEvent?.Dispose();
        if (_mutex is not null) { try { _mutex.ReleaseMutex(); } catch { } _mutex.Dispose(); }
        base.OnExit(e);
    }
}
