using System.Diagnostics;
using NAudio.CoreAudioApi;
using Windows.Graphics.Capture;

namespace Acta.Core.Capture;

public sealed record MonitorSource(IntPtr Handle, string Device, int Width, int Height, bool Primary)
{
    public string Display => $"Pantalla {Device.Replace(@"\\.\DISPLAY", "")}{(Primary ? " (principal)" : "")} · {Width}×{Height}";
}

public sealed record WindowSource(IntPtr Handle, uint ProcessId, string ProcessName, string Title)
{
    public string Display => $"{Title}  —  {ProcessName}";
}

public sealed record AudioDevice(string Id, string Name, bool IsDefault)
{
    public string Display => IsDefault ? $"{Name} (predeterminado)" : Name;
}

/// <summary>Aplicación que tiene (o tuvo hace poco) una sesión de audio abierta en el dispositivo de salida.</summary>
public sealed record AudioApp(uint ProcessId, string ProcessName, bool Playing)
{
    public string Display => Playing ? $"{ProcessName} (sonando ahora)" : ProcessName;
}

/// <summary>Fuente de video ya resuelta a una ventana o monitor concretos.</summary>
public sealed record ResolvedVideoSource(string Kind, IntPtr Handle, string Display, uint ProcessId = 0);

/// <summary>Enumera pantallas, ventanas, micrófonos y aplicaciones con audio disponibles para grabar.</summary>
public static class CaptureSources
{
    /// <summary>Procesos habituales de reuniones; se sugieren primero al elegir el audio de la llamada.</summary>
    public static readonly string[] MeetingApps =
        ["ms-teams", "teams", "zoom", "webex", "webexmta", "ciscocollabhost", "slack", "discord", "skype", "chrome", "msedge", "firefox", "brave", "opera"];

    /// <summary>Hace que una ventana propia (el indicador de grabación) no aparezca en lo que se graba.</summary>
    public static bool ExcludeFromCapture(IntPtr hwnd)
    {
        try { return Native.SetWindowDisplayAffinity(hwnd, Native.WDA_EXCLUDEFROMCAPTURE); }
        catch { return false; }
    }

    public static bool IsCaptureSupported()
    {
        try { return GraphicsCaptureSession.IsSupported(); }
        catch { return false; }
    }

    public static List<MonitorSource> Monitors()
    {
        var list = new List<MonitorSource>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) =>
        {
            var info = new Native.MONITORINFOEX { Size = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (Native.GetMonitorInfo(h, ref info))
                list.Add(new MonitorSource(h, info.Device, info.Monitor.Right - info.Monitor.Left,
                    info.Monitor.Bottom - info.Monitor.Top, (info.Flags & 1) != 0));
            return true;
        }, IntPtr.Zero);
        return list.OrderByDescending(m => m.Primary).ThenBy(m => m.Device).ToList();
    }

    public static List<WindowSource> Windows()
    {
        var list = new List<WindowSource>();
        var shell = Native.GetShellWindow();
        var self = (uint)Environment.ProcessId;
        Native.EnumWindows((h, _) =>
        {
            if (h == shell || !Native.IsWindowVisible(h) || Native.IsCloaked(h)) return true;
            var ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
            if ((ex & Native.WS_EX_TOOLWINDOW) != 0) return true;
            if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return true;
            var title = Native.WindowTitle(h);
            if (string.IsNullOrWhiteSpace(title)) return true;
            Native.GetWindowThreadProcessId(h, out var pid);
            if (pid == self) return true;
            string name;
            try { name = Process.GetProcessById((int)pid).ProcessName; }
            catch { name = "?"; }
            if (name is "TextInputHost" or "ApplicationFrameHost" && title is "Microsoft Text Input Application") return true;
            list.Add(new WindowSource(h, pid, name, title));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static List<AudioDevice> Microphones() => Devices(DataFlow.Capture);
    public static List<AudioDevice> Outputs() => Devices(DataFlow.Render);

    private static List<AudioDevice> Devices(DataFlow flow)
    {
        var list = new List<AudioDevice>();
        try
        {
            using var en = new MMDeviceEnumerator();
            string? defaultId = null;
            try { using var d = en.GetDefaultAudioEndpoint(flow, flow == DataFlow.Capture ? Role.Communications : Role.Multimedia); defaultId = d.ID; }
            catch { /* sin dispositivo predeterminado */ }
            foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                list.Add(new AudioDevice(d.ID, d.FriendlyName, d.ID == defaultId));
                d.Dispose();
            }
        }
        catch (Exception ex) { Log.Warn($"No se pudieron enumerar dispositivos de audio: {ex.Message}"); }
        return list.OrderByDescending(d => d.IsDefault).ThenBy(d => d.Name).ToList();
    }

    /// <summary>Aplicaciones con sesión de audio en la salida predeterminada (candidatas a «audio de la llamada»).</summary>
    public static List<AudioApp> AudioApps()
    {
        var apps = new Dictionary<string, AudioApp>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var device in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        var s = sessions[i];
                        var pid = s.GetProcessID;
                        if (pid == 0 || pid == (uint)Environment.ProcessId || s.IsSystemSoundsSession) continue;
                        string name;
                        try { name = Process.GetProcessById((int)pid).ProcessName; }
                        catch { continue; }
                        var playing = s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive;
                        if (!apps.TryGetValue(name, out var existing) || (playing && !existing.Playing))
                            apps[name] = new AudioApp(pid, name, playing);
                    }
                }
            }
        }
        catch (Exception ex) { Log.Warn($"No se pudieron enumerar aplicaciones con audio: {ex.Message}"); }
        return apps.Values
            .OrderByDescending(a => a.Playing)
            .ThenByDescending(a => MeetingApps.Contains(a.ProcessName.ToLowerInvariant()))
            .ThenBy(a => a.ProcessName).ToList();
    }

    /// <summary>¿El equipo permite capturar el audio de una sola aplicación? (Windows 10 2004 o posterior).</summary>
    public static bool SupportsProcessLoopback => Environment.OSVersion.Version.Build >= 19041;

    /// <summary>Busca un proceso en ejecución por nombre para capturar su audio.</summary>
    public static uint? FindProcessId(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;
        var playing = AudioApps().FirstOrDefault(a => a.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase));
        if (playing is not null) return playing.ProcessId;
        try
        {
            // El proceso con ventana principal suele ser la raíz del árbol (navegadores, Teams).
            var procs = Process.GetProcessesByName(processName);
            var main = procs.FirstOrDefault(p => p.MainWindowHandle != IntPtr.Zero) ?? procs.OrderBy(p => SafeStart(p)).FirstOrDefault();
            return main is null ? null : (uint)main.Id;
        }
        catch { return null; }
    }

    private static DateTime SafeStart(Process p)
    {
        try { return p.StartTime; } catch { return DateTime.MaxValue; }
    }

    /// <summary>
    /// Convierte la fuente guardada en la configuración en una ventana o monitor reales.
    /// Devuelve null y el motivo si ya no existe (ventana cerrada, pantalla desconectada).
    /// </summary>
    public static ResolvedVideoSource? Resolve(VideoSourceSetting? setting, out string? problem)
    {
        problem = null;
        if (setting is null) { problem = "No hay una pantalla o ventana elegida para grabar."; return null; }
        if (!IsCaptureSupported()) { problem = "Este Windows no admite la captura de pantalla (se necesita Windows 10 1903 o posterior)."; return null; }

        if (setting.Kind == "ventana")
        {
            var windows = Windows();
            var sameProcess = windows.Where(w => w.ProcessName.Equals(setting.ProcessName, StringComparison.OrdinalIgnoreCase)).ToList();
            var match = sameProcess.FirstOrDefault(w => !string.IsNullOrEmpty(setting.TitleHint) &&
                            w.Title.Contains(setting.TitleHint, StringComparison.OrdinalIgnoreCase))
                        ?? sameProcess.FirstOrDefault();
            if (match is null)
            {
                problem = $"La ventana elegida ({setting.DisplayName ?? setting.ProcessName}) no está abierta. Ábrela o elige otra fuente.";
                return null;
            }
            if (Native.IsIconic(match.Handle))
                problem = "La ventana elegida está minimizada: Windows no entrega imagen de ventanas minimizadas hasta que se restauran.";
            return new ResolvedVideoSource("ventana", match.Handle, match.Display, match.ProcessId);
        }

        var monitors = Monitors();
        var mon = monitors.FirstOrDefault(m => m.Device.Equals(setting.MonitorDevice, StringComparison.OrdinalIgnoreCase));
        if (mon is null)
        {
            if (monitors.Count == 0) { problem = "Windows no informa de ninguna pantalla conectada."; return null; }
            if (!string.IsNullOrEmpty(setting.MonitorDevice))
            {
                problem = $"La pantalla elegida ({setting.DisplayName ?? setting.MonitorDevice}) no está conectada.";
                return null;
            }
            mon = monitors[0];
        }
        return new ResolvedVideoSource("monitor", mon.Handle, mon.Display);
    }

    public static VideoSourceSetting ToSetting(MonitorSource m) =>
        new() { Kind = "monitor", MonitorDevice = m.Device, DisplayName = m.Display };

    public static VideoSourceSetting ToSetting(WindowSource w) =>
        new() { Kind = "ventana", ProcessName = w.ProcessName, TitleHint = StableTitle(w.Title), DisplayName = w.Display };

    /// <summary>Parte del título que suele mantenerse entre sesiones ("Reunión | Microsoft Teams" → "Microsoft Teams").</summary>
    private static string StableTitle(string title)
    {
        var parts = title.Split([" | ", " - ", " — ", " – "], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 1 ? parts[^1] : title;
    }
}
