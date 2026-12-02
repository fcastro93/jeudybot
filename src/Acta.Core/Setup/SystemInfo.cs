using System.Runtime.InteropServices;
using Acta.Core.Capture;
using Microsoft.Win32;

namespace Acta.Core.Setup;

/// <summary>Datos del equipo que condicionan qué modelos y funciones se pueden usar.</summary>
public sealed record SystemInfo(string WindowsName, Version WindowsVersion, string Architecture, double RamGb, int Cores)
{
    public static SystemInfo Read()
    {
        var mem = new Native.MEMORYSTATUSEX { Length = (uint)Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        Native.GlobalMemoryStatusEx(ref mem);
        var version = Environment.OSVersion.Version;
        string name;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var product = key?.GetValue("ProductName") as string ?? "Windows";
            var display = key?.GetValue("DisplayVersion") as string;
            // El registro sigue diciendo «Windows 10» en Windows 11; la compilación 22000 marca el cambio.
            if (version.Build >= 22000) product = product.Replace("Windows 10", "Windows 11");
            name = display is null ? product : $"{product} {display}";
        }
        catch { name = "Windows"; }
        return new SystemInfo(name, version, RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            Math.Round(mem.TotalPhys / 1024.0 / 1024 / 1024, 1), Environment.ProcessorCount);
    }

    /// <summary>Espacio libre en GB de la unidad que contiene la ruta, o null si no se puede saber.</summary>
    public static double? FreeGb(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return root is null ? null : Math.Round(new DriveInfo(root).AvailableFreeSpace / 1024.0 / 1024 / 1024, 1);
        }
        catch { return null; }
    }

    /// <summary>¿Se puede escribir en la carpeta? (la crea si no existe).</summary>
    public static bool CanWrite(string folder, out string? error)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, ".acta-prueba-" + Guid.NewGuid().ToString("N")[..6]);
            File.WriteAllText(probe, "");
            File.Delete(probe);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>¿Windows tiene los códecs para reproducir video dentro de la app? (faltan en las ediciones «N»).</summary>
    public static bool HasMediaPlayback()
    {
        try
        {
            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            return File.Exists(Path.Combine(system, "mfplat.dll")) && File.Exists(Path.Combine(system, "msmpeg2vdec.dll"));
        }
        catch { return true; }
    }
}
