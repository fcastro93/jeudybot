using Acta.Core;
using Acta.Core.Capture;

namespace Acta.Tests;

/// <summary>
/// Entorno aislado para cada prueba: una carpeta de datos temporal (nunca %LOCALAPPDATA%\Acta)
/// y una copia del proyecto ficticio de ejemplos/ como carpeta de trabajo.
/// </summary>
public sealed class TestEnvironment : IDisposable
{
    static TestEnvironment()
    {
        // La app fija es-ES; las pruebas también, para detectar formatos con coma decimal que rompan a FFmpeg.
        var culture = new System.Globalization.CultureInfo("es-ES");
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentCulture = culture;
    }

    public TestEnvironment(bool copyExampleProject = false)
    {
        Root = Path.Combine(Path.GetTempPath(), "acta-pruebas", Guid.NewGuid().ToString("N")[..10]);
        Paths = new AppPaths(Path.Combine(Root, "datos"));
        Settings = new SettingsStore(Paths);
        WorkFolder = Path.Combine(Root, "trabajo");
        Recordings = Path.Combine(Root, "grabaciones");
        Directory.CreateDirectory(WorkFolder);
        Directory.CreateDirectory(Recordings);
        if (copyExampleProject) CopyDirectory(ExampleProject, WorkFolder);
        Settings.Update(s => { s.WorkFolder = WorkFolder; s.RecordingsFolder = Recordings; });
        Media = new MediaTools(Paths, Settings);
    }

    public string Root { get; }
    public AppPaths Paths { get; }
    public SettingsStore Settings { get; }
    public MediaTools Media { get; }
    public string WorkFolder { get; }
    public string Recordings { get; }

    /// <summary>Si es true, la carpeta temporal se conserva al terminar (para inspeccionarla a mano).</summary>
    public bool Keep { get; set; }

    public static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "global.json"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("No se encontró la raíz del repositorio.");
        }
    }

    public static string ExampleProject => Path.Combine(RepoRoot, "ejemplos", "proyecto-ficticio");

    public static void CopyDirectory(string from, string to)
    {
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(from, to));
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(from, to), overwrite: true);
    }

    public void Dispose()
    {
        if (Keep) return;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Root, recursive: true); } catch { /* algún archivo sigue en uso */ }
    }
}

/// <summary>Categorías: «Unidad» corre en cualquier equipo; «Equipo» necesita hardware y componentes reales.</summary>
public static class Categories
{
    public const string Trait = "Categoria";
    public const string Unit = "Unidad";
    public const string Machine = "Equipo";
}
