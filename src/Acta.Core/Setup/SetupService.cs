using System.Diagnostics;
using System.IO.Compression;
using Acta.Core.Ai;
using Acta.Core.Capture;
using Acta.Core.Indexing;
using Acta.Core.Voice;

namespace Acta.Core.Setup;

public enum CheckState { Ok, Warning, Missing, Failed }

public enum ActionKind
{
    /// <summary>Descarga e instala desde la app (pide confirmación y muestra el tamaño).</summary>
    Install,
    /// <summary>Acción local inmediata (p. ej. iniciar Ollama).</summary>
    Run,
    /// <summary>Abre la fuente oficial; el resto son pasos manuales.</summary>
    Open,
}

public sealed class SetupAction
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public ActionKind Kind { get; init; } = ActionKind.Install;
    /// <summary>Qué se descarga, de dónde y dónde queda.</summary>
    public string? Description { get; init; }
    public string? Url { get; init; }
    /// <summary>Tamaño conocido de antemano; si es null se consulta a la fuente al confirmar.</summary>
    public long? Bytes { get; init; }
    /// <summary>Pasos que debe hacer el usuario a mano (instaladores con permisos, ajustes de Windows).</summary>
    public string[]? Steps { get; init; }
    public bool Primary { get; init; }
}

public sealed class CheckItem
{
    public required string Id { get; init; }
    public required string Group { get; init; }
    public required string Title { get; init; }
    /// <summary>Indispensable para usar la app; lo demás es opcional.</summary>
    public bool Required { get; init; }
    /// <summary>Funciones que dependen de este elemento.</summary>
    public required string Features { get; init; }
    public CheckState State { get; set; }
    public string Detail { get; set; } = "";
    public List<SetupAction> Actions { get; } = [];
}

public sealed record FunctionalTest(bool Ok, string Summary, string? Detail = null, string? FilePath = null);

/// <summary>
/// Diagnóstico del equipo e instalación de componentes para el asistente de primer inicio.
/// Reutiliza lo que ya funcione; nada se descarga sin que el usuario lo confirme.
/// </summary>
public sealed class SetupService
{
    public const string TestPhrase = "La reunión con el cliente empieza a las dos de la tarde.";

    private readonly AppPaths _paths;
    private readonly SettingsStore _settings;
    private readonly OllamaClient _ollama;
    private readonly Transcriber _transcriber;
    private readonly SpeechService _speech;
    private readonly MediaTools _media;

    public SetupService(AppPaths paths, SettingsStore settings, OllamaClient ollama, Transcriber transcriber, SpeechService speech, MediaTools media)
    {
        _paths = paths;
        _settings = settings;
        _ollama = ollama;
        _transcriber = transcriber;
        _speech = speech;
        _media = media;
    }

    public SystemInfo System { get; private set; } = SystemInfo.Read();

    // =====================================================================
    //  Diagnóstico
    // =====================================================================

    public async Task<List<CheckItem>> RunAsync(CancellationToken ct = default)
    {
        System = SystemInfo.Read();
        var items = new List<CheckItem>();
        var s = _settings.Current;

        // ---------- Equipo ----------
        var win = new CheckItem
        {
            Id = "windows", Group = "Equipo", Title = "Versión de Windows", Required = true,
            Features = "Toda la aplicación",
            Detail = $"{System.WindowsName} (compilación {System.WindowsVersion.Build}), {System.Architecture}",
        };
        if (System.Architecture != "x64")
        {
            win.State = CheckState.Failed;
            win.Detail += ". Esta versión de la app es solo para equipos x64.";
        }
        else if (System.WindowsVersion.Build < 19041)
        {
            win.State = CheckState.Failed;
            win.Detail += ". Se necesita Windows 10 versión 2004 (compilación 19041) o posterior.";
            win.Actions.Add(new SetupAction
            {
                Id = "abrir:ms-settings:windowsupdate", Label = "Abrir Windows Update", Kind = ActionKind.Open, Url = "ms-settings:windowsupdate",
                Steps = ["Instala las actualizaciones pendientes de Windows.", "Reinicia el equipo y vuelve a comprobar."],
            });
        }
        items.Add(win);

        items.Add(new CheckItem
        {
            Id = "memoria", Group = "Equipo", Title = "Memoria y procesador",
            Features = "Tamaño de los modelos de chat y de transcripción",
            State = System.RamGb < 7.5 ? CheckState.Warning : CheckState.Ok,
            Detail = $"{System.RamGb:0.#} GB de memoria, {System.Cores} núcleos lógicos" +
                     (System.RamGb < 7.5 ? ". Con menos de 8 GB se recomiendan los modelos más ligeros." : ""),
        });

        var dataFree = SystemInfo.FreeGb(_paths.Root);
        var recFolder = s.RecordingsFolder ?? AppPaths.DefaultRecordingsFolder();
        var recFree = SystemInfo.FreeGb(recFolder);
        var minFree = new[] { dataFree, recFree }.Where(v => v is not null).Select(v => v!.Value).DefaultIfEmpty(0).Min();
        items.Add(new CheckItem
        {
            Id = "disco", Group = "Equipo", Title = "Espacio libre",
            Features = "Descarga de modelos y almacenamiento de grabaciones (de 150 MB a 1 GB por hora de reunión, según cuánto cambie la pantalla)",
            State = minFree < 3 ? CheckState.Failed : minFree < 10 ? CheckState.Warning : CheckState.Ok,
            Detail = $"Datos de la app: {dataFree:0.#} GB libres en {Path.GetPathRoot(_paths.Root)}. " +
                     $"Grabaciones: {recFree:0.#} GB libres en {Path.GetPathRoot(Path.GetFullPath(recFolder))}." +
                     (minFree < 10 ? " Conviene tener al menos 10 GB libres." : ""),
        });

        var work = new CheckItem
        {
            Id = "carpeta-trabajo", Group = "Equipo", Title = "Carpeta de trabajo", Required = true,
            Features = "Tablero con contexto, consultas sobre la bitácora, documentos y entregables",
        };
        if (string.IsNullOrWhiteSpace(s.WorkFolder)) { work.State = CheckState.Missing; work.Detail = "Aún no se ha elegido."; }
        else if (!Directory.Exists(s.WorkFolder)) { work.State = CheckState.Failed; work.Detail = $"No existe: {s.WorkFolder}"; }
        else
        {
            var hasJournal = Directory.Exists(Path.Combine(s.WorkFolder, ".bitacora"));
            var hasContext = File.Exists(Path.Combine(s.WorkFolder, "contexto-proyecto.md"));
            work.State = CheckState.Ok;
            work.Detail = $"{s.WorkFolder} (solo lectura). " +
                          (hasContext ? "Tiene contexto-proyecto.md" : "Sin contexto-proyecto.md") + " y " +
                          (hasJournal ? "carpeta .bitacora." : "sin carpeta .bitacora (se indexarán solo documentos).");
        }
        items.Add(work);

        var rec = new CheckItem
        {
            Id = "carpeta-grabaciones", Group = "Equipo", Title = "Carpeta de grabaciones", Required = true,
            Features = "Guardar video, audio, capturas y clips de las reuniones",
        };
        if (SystemInfo.CanWrite(recFolder, out var recError)) { rec.State = CheckState.Ok; rec.Detail = recFolder; }
        else { rec.State = CheckState.Failed; rec.Detail = $"No se puede escribir en {recFolder}: {recError}"; }
        items.Add(rec);

        // ---------- Asistente local (Ollama) ----------
        var exe = OllamaClient.FindExe();
        var version = await _ollama.VersionAsync(ct);
        var ollama = new CheckItem
        {
            Id = "ollama", Group = "Asistente local", Title = "Ollama",
            Features = "Respuestas redactadas en el chat, resumen de reuniones y borradores de mensajes. Sin Ollama, el chat muestra los extractos encontrados y los resúmenes se hacen con reglas simples.",
        };
        if (version is not null) { ollama.State = CheckState.Ok; ollama.Detail = $"Responde en {s.OllamaUrl} (versión {version})."; }
        else if (exe is not null)
        {
            ollama.State = CheckState.Warning;
            ollama.Detail = $"Está instalado ({exe}) pero no responde en {s.OllamaUrl}.";
            ollama.Actions.Add(new SetupAction { Id = "iniciar-ollama", Label = "Iniciar Ollama", Kind = ActionKind.Run, Primary = true });
        }
        else
        {
            ollama.State = CheckState.Missing;
            ollama.Detail = "No está instalado.";
            ollama.Actions.Add(new SetupAction
            {
                Id = "instalar-ollama", Label = "Descargar e instalar Ollama", Primary = true, Url = "https://ollama.com/download/OllamaSetup.exe",
                Description = "Se descarga el instalador oficial (ollama.com) y se abre. El instalador es de Ollama y pide su propia confirmación; no necesita permisos de administrador.",
                Steps = ["Cuando se abra el instalador de Ollama, pulsa «Install».", "Al terminar, Ollama queda en segundo plano (icono junto al reloj).", "Vuelve aquí y pulsa «Volver a comprobar»."],
            });
            ollama.Actions.Add(new SetupAction
            {
                Id = "abrir:https://ollama.com/download/windows", Label = "Abrir la página oficial", Kind = ActionKind.Open, Url = "https://ollama.com/download/windows",
                Steps = ["Descarga «OllamaSetup.exe» desde ollama.com.", "Ejecútalo y pulsa «Install».", "Vuelve aquí y pulsa «Volver a comprobar»."],
            });
        }
        items.Add(ollama);

        var chat = new CheckItem
        {
            Id = "modelo-chat", Group = "Asistente local", Title = "Modelo de chat",
            Features = "Calidad y velocidad de las respuestas, resúmenes y borradores",
        };
        var recommended = ModelAdvisor.Recommend(System.RamGb);
        if (version is null)
        {
            chat.State = CheckState.Missing;
            chat.Detail = $"Se comprobará cuando Ollama responda. Para este equipo se recomienda {recommended.Name} ({recommended.SizeGb:0.#} GB).";
        }
        else
        {
            List<OllamaModel> installed = [];
            try { installed = await _ollama.ModelsAsync(ct); } catch (Exception ex) { Log.Warn($"No se pudo listar modelos: {ex.Message}"); }
            var configured = installed.FirstOrDefault(m => m.Name == s.ChatModel);
            var best = configured ?? ModelAdvisor.BestInstalled(installed, System.RamGb);
            if (best is not null)
            {
                chat.State = CheckState.Ok;
                chat.Detail = $"{best.Name} ({TimeFormatBytes(best.Bytes)}), ya descargado" + (configured is null ? "; se usará este." : ".");
                if (s.ChatModel != best.Name) _settings.Update(x => x.ChatModel = best.Name);
            }
            else
            {
                chat.State = CheckState.Missing;
                chat.Detail = installed.Count == 0
                    ? $"Ollama no tiene modelos. Para {System.RamGb:0.#} GB de memoria se recomienda {recommended.Name}."
                    : $"Los modelos instalados no caben bien en {System.RamGb:0.#} GB de memoria. Se recomienda {recommended.Name}.";
            }
            if (best is null || best.Name != recommended.Name && installed.All(m => m.Name != recommended.Name))
            {
                foreach (var option in new[] { recommended }.Concat(ModelAdvisor.LighterThan(recommended).Take(2)))
                {
                    if (installed.Any(m => m.Name == option.Name)) continue;
                    chat.Actions.Add(new SetupAction
                    {
                        Id = "modelo-chat:" + option.Name,
                        Label = option == recommended ? $"Descargar {option.Name} (recomendado)" : $"Descargar {option.Name} ({option.Label.ToLowerInvariant()})",
                        Primary = best is null && option == recommended,
                        Description = $"{option.Description} Lo descarga Ollama desde su catálogo oficial (ollama.com/library) y lo guarda en su propia carpeta de modelos.",
                        Bytes = (long)(option.SizeGb * 1e9),
                    });
                }
            }
        }
        items.Add(chat);

        // ---------- Voz ----------
        var (engineOk, engineDetail) = Transcriber.CheckEngine();
        var engine = new CheckItem
        {
            Id = "whisper-motor", Group = "Voz", Title = "Motor de transcripción (whisper.cpp)",
            Features = "Dictado de tareas, preguntas por voz y transcripción de reuniones",
            State = engineOk ? CheckState.Ok : CheckState.Failed,
            Detail = engineOk ? "Incluido en la app y cargado correctamente." : "No se pudo cargar: " + engineDetail,
        };
        if (!engineOk)
            engine.Actions.Add(new SetupAction
            {
                Id = "abrir:https://aka.ms/vs/17/release/vc_redist.x64.exe", Label = "Descargar Visual C++ Redistributable (Microsoft)", Kind = ActionKind.Open,
                Url = "https://aka.ms/vs/17/release/vc_redist.x64.exe",
                Steps = ["Ejecuta el instalador de Microsoft que se descarga (pide permisos de administrador).", "Reinicia la app y vuelve a comprobar."],
            });
        items.Add(engine);

        var wModel = new CheckItem
        {
            Id = "whisper-modelo", Group = "Voz", Title = "Modelo de transcripción en español",
            Features = "Dictado de tareas, preguntas por voz y transcripción de reuniones",
        };
        var active = _transcriber.ActiveModelPath();
        var wRecommended = Transcriber.Recommend(System.RamGb, System.Cores);
        if (active is not null)
        {
            wModel.State = CheckState.Ok;
            wModel.Detail = $"{Path.GetFileName(active)} ({TimeFormatBytes(new FileInfo(active).Length)}), ya descargado.";
            if (s.WhisperModel != Path.GetFileName(active)) _settings.Update(x => x.WhisperModel = Path.GetFileName(active));
        }
        else
        {
            wModel.State = CheckState.Missing;
            wModel.Detail = $"No hay ningún modelo. Para este equipo se recomienda «{wRecommended.Label}».";
        }
        var installedWhisper = _transcriber.InstalledModels();
        foreach (var m in Transcriber.Catalog.Reverse().Where(m => m.Bytes <= wRecommended.Bytes && !installedWhisper.Contains(m.File)))
        {
            if (active is not null && Transcriber.Catalog.First(c => c.File == m.File).Bytes <= (Transcriber.Catalog.FirstOrDefault(c => c.File == Path.GetFileName(active))?.Bytes ?? 0)) continue;
            wModel.Actions.Add(new SetupAction
            {
                Id = "whisper:" + m.File,
                Label = m == wRecommended ? $"Descargar modelo «{m.Label}» (recomendado)" : $"Descargar modelo «{m.Label}» (más ligero)",
                Primary = active is null && m == wRecommended,
                Description = $"{m.Description} Se descarga de Hugging Face (ggerganov/whisper.cpp, el repositorio oficial de modelos de whisper.cpp) a {_paths.WhisperDir} y se verifica con SHA-256.",
                Url = m.Url, Bytes = m.Bytes,
            });
        }
        items.Add(wModel);

        var voice = new CheckItem
        {
            Id = "voz", Group = "Voz", Title = "Voz local en español",
            Features = "Lectura en voz alta de las respuestas (el chat de texto funciona sin ella)",
        };
        var activeVoice = _speech.ActiveVoice();
        if (activeVoice is not null)
        {
            voice.State = CheckState.Ok;
            voice.Detail = $"{activeVoice.Display}. Funciona sin conexión.";
        }
        else
        {
            voice.State = CheckState.Missing;
            voice.Detail = "Windows no tiene ninguna voz en español instalada y no hay una voz de Piper.";
            var pv = SpeechService.PiperVoices[0];
            voice.Actions.Add(new SetupAction
            {
                Id = "piper:" + pv.File, Label = $"Instalar Piper con voz «{pv.Label}»", Primary = true,
                Description = $"Se descarga Piper (github.com/rhasspy/piper, versión oficial para Windows) y la voz {pv.File} (huggingface.co/rhasspy/piper-voices) a {_paths.PiperDir}.",
                Bytes = SpeechService.PiperZipBytes + pv.Bytes,
            });
            voice.Actions.Add(new SetupAction
            {
                Id = "abrir:ms-settings:speech", Label = "Añadir una voz de Windows", Kind = ActionKind.Open, Url = "ms-settings:speech",
                Steps = ["En «Voz», pulsa «Agregar voces».", "Busca «Español» (España o México) y pulsa «Agregar».", "Espera a que termine la descarga y pulsa aquí «Volver a comprobar»."],
            });
        }
        items.Add(voice);

        // ---------- Grabación ----------
        var ffmpeg = new CheckItem
        {
            Id = "ffmpeg", Group = "Grabación", Title = "FFmpeg (codificación de video y audio)",
            Features = "Grabar reuniones, transcribirlas, exportar clips y sacar capturas de un momento del video",
        };
        var ffmpegPath = _media.FindFfmpeg();
        if (ffmpegPath is not null)
        {
            ffmpeg.State = CheckState.Ok;
            ffmpeg.Detail = $"Versión {await _media.VersionAsync(ct) ?? "desconocida"} en {ffmpegPath}" +
                            (ffmpegPath.StartsWith(_paths.Root, StringComparison.OrdinalIgnoreCase) ? "." : " (ya estaba en el equipo; se reutiliza).");
        }
        else
        {
            ffmpeg.State = CheckState.Missing;
            ffmpeg.Detail = "No está instalado.";
            ffmpeg.Actions.Add(new SetupAction
            {
                Id = "instalar-ffmpeg", Label = "Descargar FFmpeg", Primary = true, Url = FfmpegZipUrl,
                Description = $"Se descarga la compilación «essentials» para Windows de gyan.dev (enlazada desde ffmpeg.org/download.html), se verifica con el SHA-256 que publica la fuente y se extrae ffmpeg.exe a {_paths.FfmpegDir}. No cambia el PATH ni necesita permisos de administrador.",
            });
            ffmpeg.Actions.Add(new SetupAction
            {
                Id = "abrir:https://ffmpeg.org/download.html#build-windows", Label = "Abrir la página oficial", Kind = ActionKind.Open, Url = "https://ffmpeg.org/download.html#build-windows",
                Steps = ["Descarga una compilación para Windows (gyan.dev o BtbN).", $"Copia ffmpeg.exe dentro de {_paths.FfmpegDir} o añádelo al PATH.", "Pulsa «Volver a comprobar»."],
            });
        }
        items.Add(ffmpeg);

        var capture = new CheckItem
        {
            Id = "captura", Group = "Grabación", Title = "Captura de pantalla o ventana",
            Features = "Video de la reunión y capturas de los momentos marcados",
        };
        if (!CaptureSources.IsCaptureSupported())
        {
            capture.State = CheckState.Failed;
            capture.Detail = "Este Windows no admite Windows.Graphics.Capture (se necesita Windows 10 1903 o posterior con escritorio activo).";
        }
        else
        {
            var monitors = CaptureSources.Monitors();
            var resolved = s.VideoSource is null ? null : CaptureSources.Resolve(s.VideoSource, out _);
            capture.State = monitors.Count > 0 ? CheckState.Ok : CheckState.Failed;
            capture.Detail = monitors.Count == 0 ? "Windows no informa de ninguna pantalla."
                : $"{monitors.Count} pantalla(s) disponibles. " + (s.VideoSource is null
                    ? "Aún no has elegido qué grabar; por defecto será la pantalla principal."
                    : resolved is null ? $"La fuente elegida ({s.VideoSource.DisplayName}) no está disponible ahora." : $"Fuente elegida: {resolved.Display}.");
            if (s.VideoSource is not null && resolved is null && monitors.Count > 0) capture.State = CheckState.Warning;
        }
        items.Add(capture);

        var mics = CaptureSources.Microphones();
        var chosenMic = mics.FirstOrDefault(m => m.Id == s.MicDeviceId);
        items.Add(new CheckItem
        {
            Id = "microfono", Group = "Grabación", Title = "Micrófono",
            Features = "Tu voz en las reuniones, dictado de tareas y preguntas por voz",
            State = mics.Count == 0 ? CheckState.Missing : s.MicDeviceId is not null && chosenMic is null ? CheckState.Warning : CheckState.Ok,
            Detail = mics.Count == 0 ? "Windows no tiene ningún micrófono activo. Conecta uno o revisa Ajustes › Privacidad › Micrófono."
                : s.MicDeviceId is not null && chosenMic is null ? "El micrófono elegido no está conectado; se usará el predeterminado: " + mics[0].Name
                : $"{(chosenMic ?? mics[0]).Name}" + (chosenMic is null ? " (predeterminado de Windows)." : "."),
        });

        var outputs = CaptureSources.Outputs();
        var callItem = new CheckItem
        {
            Id = "audio-llamada", Group = "Grabación", Title = "Audio de la llamada",
            Features = "La voz de los demás participantes en la grabación",
        };
        if (outputs.Count == 0) { callItem.State = CheckState.Missing; callItem.Detail = "Windows no tiene ninguna salida de audio activa."; }
        else
        {
            var (_, description, notice) = MeetingRecorder.DescribeCallAudio(s.CallAudioMode, s.CallAudioProcess);
            callItem.State = CheckState.Ok;
            callItem.Detail = (CaptureSources.SupportsProcessLoopback
                ? "Este Windows permite grabar solo el audio de la aplicación de reunión. "
                : "Este Windows solo permite grabar el audio general del sistema. ") +
                $"Ahora mismo: {description.ToLowerInvariant()}." + (s.CallAudioMode == "aplicacion" && notice is not null ? " " + notice : "");
        }
        items.Add(callItem);

        items.Add(new CheckItem
        {
            Id = "reproductor", Group = "Grabación", Title = "Reproducción de video en la app",
            Features = "Ver la grabación y saltar al minuto exacto desde la ficha de la reunión",
            State = SystemInfo.HasMediaPlayback() ? CheckState.Ok : CheckState.Warning,
            Detail = SystemInfo.HasMediaPlayback() ? "Windows tiene los códecs necesarios."
                : "Faltan los componentes multimedia de Windows (ediciones «N»). Instala «Media Feature Pack» desde Ajustes › Aplicaciones › Características opcionales. Mientras tanto la grabación se puede abrir con otro reproductor.",
        });

        // ---------- Claude Code ----------
        var claude = ClaudeCli.Find();
        var claudeItem = new CheckItem
        {
            Id = "claude", Group = "Claude Code", Title = "Claude Code (opcional)",
            Features = "Abrir «Consultar a Claude» y «Analizar con Claude» directamente en una terminal. Sin él, la app copia la pregunta para que la pegues donde uses Claude.",
            State = claude is null ? CheckState.Missing : CheckState.Ok,
            Detail = claude is null ? "No se encontró el comando «claude»." : $"Encontrado en {claude}. Usa tu propia cuenta; la app no guarda credenciales.",
        };
        if (claude is null)
            claudeItem.Actions.Add(new SetupAction
            {
                Id = "abrir:https://code.claude.com/docs/en/setup", Label = "Ver la instalación oficial", Kind = ActionKind.Open, Url = "https://code.claude.com/docs/en/setup",
                Steps = ["Abre PowerShell.", "Ejecuta el instalador oficial:  irm https://claude.ai/install.ps1 | iex", "Ejecuta «claude» una vez e inicia sesión con tu cuenta.", "Vuelve aquí y pulsa «Volver a comprobar»."],
            });
        items.Add(claudeItem);

        return items;
    }

    private static string TimeFormatBytes(long bytes) => Data.TimeFormat.Bytes(bytes);

    /// <summary>¿Se puede dar por terminada la configuración? Solo bloquea lo indispensable.</summary>
    public static bool CanFinish(IEnumerable<CheckItem> items) =>
        items.Where(i => i.Required).All(i => i.State is CheckState.Ok or CheckState.Warning);

    // =====================================================================
    //  Instalación
    // =====================================================================

    public const string FfmpegZipUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";
    public const string OllamaSetupUrl = "https://ollama.com/download/OllamaSetup.exe";

    /// <summary>Tamaño de la descarga, consultando a la fuente cuando no se conoce de antemano.</summary>
    public async Task<long?> ResolveSizeAsync(SetupAction action, CancellationToken ct = default)
    {
        if (action.Id.StartsWith("modelo-chat:"))
            return await _ollama.RemoteSizeAsync(action.Id["modelo-chat:".Length..], ct) ?? action.Bytes;
        if (action.Bytes is not null) return action.Bytes;
        return action.Id switch
        {
            "instalar-ffmpeg" => await Downloader.SizeAsync(FfmpegZipUrl, ct),
            "instalar-ollama" => await Downloader.SizeAsync(OllamaSetupUrl, ct),
            _ => null,
        };
    }

    /// <summary>Ejecuta una acción de instalación o arranque. Las de tipo «abrir» las resuelve la interfaz.</summary>
    public async Task ExecuteAsync(SetupAction action, IProgress<TransferProgress>? progress, CancellationToken ct = default)
    {
        var id = action.Id;
        if (id == "iniciar-ollama")
        {
            progress?.Report(new TransferProgress("Iniciando Ollama", 0, null));
            if (!await _ollama.TryStartAsync(ct)) throw new InvalidOperationException("Ollama no respondió después de iniciarlo. Ábrelo desde el menú Inicio y vuelve a comprobar.");
        }
        else if (id == "instalar-ollama") await InstallOllamaAsync(progress, ct);
        else if (id == "instalar-ffmpeg") await InstallFfmpegAsync(progress, ct);
        else if (id.StartsWith("modelo-chat:")) await PullChatModelAsync(id["modelo-chat:".Length..], progress, ct);
        else if (id.StartsWith("whisper:")) await InstallWhisperModelAsync(id["whisper:".Length..], progress, ct);
        else if (id.StartsWith("piper:")) await InstallPiperAsync(id["piper:".Length..], progress, ct);
        else throw new NotSupportedException($"Acción desconocida: {id}");
    }

    public async Task InstallFfmpegAsync(IProgress<TransferProgress>? progress, CancellationToken ct = default)
    {
        var sha = await Downloader.TextAsync(FfmpegZipUrl + ".sha256", ct);
        if (sha is null || sha.Length != 64)
            throw new InvalidOperationException("No se pudo obtener la suma de verificación de FFmpeg desde gyan.dev. Comprueba la conexión y reintenta.");
        var zip = Path.Combine(_paths.Downloads, "ffmpeg-release-essentials.zip");
        await Downloader.DownloadAsync(FfmpegZipUrl, zip, sha, "Descargando FFmpeg", progress, ct);

        progress?.Report(new TransferProgress("Extrayendo FFmpeg", 0, null));
        await Task.Run(() =>
        {
            Directory.CreateDirectory(_paths.FfmpegDir);
            using var archive = ZipFile.OpenRead(zip);
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                // Solo hace falta ffmpeg.exe y su licencia.
                var keep = name.EndsWith("/bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
                           Path.GetFileName(name).Equals("LICENSE", StringComparison.OrdinalIgnoreCase) ||
                           Path.GetFileName(name).Equals("README.txt", StringComparison.OrdinalIgnoreCase);
                if (!keep) continue;
                entry.ExtractToFile(Path.Combine(_paths.FfmpegDir, Path.GetFileName(name)), overwrite: true);
            }
        }, ct);
        try { File.Delete(zip); } catch { }
        if (!File.Exists(Path.Combine(_paths.FfmpegDir, "ffmpeg.exe")))
            throw new InvalidOperationException("El archivo descargado no contenía ffmpeg.exe.");
    }

    public async Task InstallWhisperModelAsync(string file, IProgress<TransferProgress>? progress, CancellationToken ct = default)
    {
        var model = Transcriber.Catalog.FirstOrDefault(m => m.File == file) ?? throw new ArgumentException($"Modelo desconocido: {file}");
        await Downloader.DownloadAsync(model.Url, _transcriber.ModelPath(model.File), model.Sha256, $"Descargando el modelo «{model.Label}»", progress, ct);
        _settings.Update(s => s.WhisperModel = model.File);
        _transcriber.Unload();
    }

    public async Task PullChatModelAsync(string name, IProgress<TransferProgress>? progress, CancellationToken ct = default)
    {
        if (!await _ollama.IsRunningAsync(ct)) throw new InvalidOperationException("Ollama no responde. Inícialo antes de descargar un modelo.");
        var relay = new Progress<PullProgress>(p => progress?.Report(new TransferProgress(
            p.Total > 0 ? $"Descargando {name}" : $"Ollama: {p.Status}", p.Completed, p.Total > 0 ? p.Total : null)));
        await _ollama.PullAsync(name, relay, ct);
        _settings.Update(s => s.ChatModel = name);
    }

    public async Task InstallPiperAsync(string voiceFile, IProgress<TransferProgress>? progress, CancellationToken ct = default)
    {
        var voice = SpeechService.PiperVoices.FirstOrDefault(v => v.File == voiceFile) ?? throw new ArgumentException($"Voz desconocida: {voiceFile}");
        if (_speech.FindPiperExe() is null)
        {
            var zip = Path.Combine(_paths.Downloads, "piper_windows_amd64.zip");
            await Downloader.DownloadAsync(SpeechService.PiperZipUrl, zip, null, "Descargando Piper", progress, ct);
            progress?.Report(new TransferProgress("Extrayendo Piper", 0, null));
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, _paths.PiperDir, overwriteFiles: true), ct);
            try { File.Delete(zip); } catch { }
        }
        var target = Path.Combine(_speech.PiperVoicesDir, voice.File);
        await Downloader.DownloadAsync(voice.ConfigUrl, target + ".json", null, "Descargando la configuración de la voz", progress, ct);
        await Downloader.DownloadAsync(voice.Url, target, voice.Sha256, $"Descargando la voz «{voice.Label}»", progress, ct);
        _settings.Update(s => { s.TtsEngine = "piper"; s.TtsVoice = target; });
    }

    /// <summary>Descarga el instalador oficial de Ollama y lo abre; el usuario completa la instalación.</summary>
    public async Task InstallOllamaAsync(IProgress<TransferProgress>? progress, CancellationToken ct = default)
    {
        var installer = Path.Combine(_paths.Downloads, "OllamaSetup.exe");
        await Downloader.DownloadAsync(OllamaSetupUrl, installer, null, "Descargando el instalador de Ollama", progress, ct);
        progress?.Report(new TransferProgress("Esperando a que termines el instalador de Ollama", 0, null));
        using var p = Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true })
                      ?? throw new InvalidOperationException("No se pudo abrir el instalador de Ollama.");
        await p.WaitForExitAsync(ct);
        try { File.Delete(installer); } catch { }
        // El instalador arranca Ollama al terminar; se le da un momento antes de volver a comprobar.
        for (var i = 0; i < 20 && !await _ollama.IsRunningAsync(ct); i++) await Task.Delay(1000, ct);
    }

    // =====================================================================
    //  Pruebas de funcionamiento real
    // =====================================================================

    /// <summary>Pide una respuesta breve a Ollama con el modelo configurado.</summary>
    public async Task<FunctionalTest> TestOllamaAsync(CancellationToken ct = default)
    {
        var model = _settings.Current.ChatModel;
        if (!await _ollama.IsRunningAsync(ct)) return new(false, "Ollama no responde.");
        if (string.IsNullOrEmpty(model)) return new(false, "No hay un modelo de chat elegido.");
        try
        {
            var sw = Stopwatch.StartNew();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(3));
            var reply = await _ollama.ChatAsync(model,
                [new("system", "Eres un asistente que responde en español, en una sola frase corta."),
                 new("user", "Di «listo» y cuántos días tiene una semana.")], maxTokens: 40, ct: cts.Token);
            if (string.IsNullOrWhiteSpace(reply)) return new(false, $"{model} no devolvió texto.");
            return new(true, $"{model} respondió en {sw.Elapsed.TotalSeconds:0.0} s.", reply.Trim());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(false, $"{model} tardó más de 3 minutos en responder. Prueba un modelo más ligero."); }
        catch (Exception ex) { return new(false, $"Ollama falló con {model}.", ex.Message); }
    }

    /// <summary>Lee una frase en voz alta por la salida elegida.</summary>
    public async Task<FunctionalTest> TestVoiceAsync(CancellationToken ct = default)
    {
        var voice = _speech.ActiveVoice();
        if (voice is null) return new(false, "No hay ninguna voz en español.");
        try
        {
            await _speech.SpeakAsync("Hola. Esta es la voz local de Acta. Si me escuchas, la lectura en español funciona.", ct);
            return new(true, $"Se reprodujo la frase con {voice.Display}.", "Si no la oíste, revisa la salida de audio elegida en Configuración.");
        }
        catch (Exception ex) { return new(false, "No se pudo reproducir la frase.", ex.Message); }
    }

    /// <summary>
    /// Transcribe una muestra en español. La muestra se genera con la voz local (así no hace falta
    /// Internet ni micrófono) y se compara con la frase original.
    /// </summary>
    public async Task<FunctionalTest> TestTranscriptionAsync(CancellationToken ct = default)
    {
        if (!_transcriber.IsReady) return new(false, "Falta el modelo de transcripción.");
        if (!_speech.IsReady) return new(false, "Para generar la muestra hace falta una voz en español. Usa «Probar con el micrófono».");
        var raw = _paths.NewTempFile(".wav");
        var wav = _paths.NewTempFile(".wav");
        try
        {
            await _speech.SynthesizeAsync(TestPhrase, raw, ct);
            AudioConvert.ToWhisperWav(raw, wav);
            return await TranscribeSampleAsync(wav, TestPhrase, ct);
        }
        catch (Exception ex) { return new(false, "La transcripción de prueba falló.", ex.Message); }
        finally
        {
            try { File.Delete(raw); File.Delete(wav); } catch { }
        }
    }

    /// <summary>Transcribe una muestra ya grabada (p. ej. con el micrófono) y, si se indica, la compara.</summary>
    public async Task<FunctionalTest> TranscribeSampleAsync(string wav16k, string? expected, CancellationToken ct = default)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            var segments = await _transcriber.TranscribeWavAsync(wav16k, ct: ct);
            var text = string.Join(" ", segments.Select(s => s.Text)).Trim();
            if (text.Length == 0) return new(false, "No se reconoció ninguna palabra en la muestra.");
            if (expected is null) return new(true, $"Transcrito en {sw.Elapsed.TotalSeconds:0.0} s.", text);
            var overlap = SpanishText.WordOverlap(expected, text);
            return new(overlap >= 0.6, overlap >= 0.6
                ? $"Transcripción correcta en {sw.Elapsed.TotalSeconds:0.0} s ({overlap:P0} de las palabras)."
                : $"La transcripción no coincide con la muestra ({overlap:P0} de las palabras).", text);
        }
        catch (Exception ex) { return new(false, "La transcripción falló.", ex.Message); }
    }

    /// <summary>Grabación de prueba de pantalla, micrófono y audio de la llamada.</summary>
    public async Task<(FunctionalTest Test, RecordingResult? Result)> TestRecordingAsync(int seconds = 6, CancellationToken ct = default)
    {
        if (!_media.IsAvailable) return (new(false, "Falta FFmpeg para grabar."), null);
        var s = _settings.Current;
        var source = CaptureSources.Resolve(s.VideoSource ?? new VideoSourceSetting(), out var problem);
        if (source is null) return (new(false, "No se puede grabar la pantalla.", problem), null);

        var folder = Path.Combine(_paths.Temp, "prueba-grabacion");
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch { }
        await using var recorder = new MeetingRecorder(_media);
        try
        {
            await recorder.StartAsync(new RecordingOptions
            {
                Video = source, OutputFolder = folder, MicDeviceId = s.MicDeviceId, CallOutputDeviceId = s.CallOutputDeviceId,
                CallAudioMode = s.CallAudioMode, CallAudioProcess = s.CallAudioProcess, Fps = s.Fps, SuggestCaptures = false,
            });
            await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
            var result = await recorder.StopAsync();
            var lines = new List<string>
            {
                $"Video: {(result.VideoPath is null ? "no se generó" : $"{result.VideoFrames} fotogramas de {source.Display}")}.",
                $"Micrófono: {(!result.MicRecorded ? "no se pudo grabar" : result.MicPeak > 0.02 ? "se oyó tu voz" : "grabó, pero casi en silencio (habla durante la prueba)")}.",
                $"Audio de la llamada ({(result.CallAudio.StartsWith("aplicacion") ? "solo la aplicación elegida" : "audio general del sistema")}): " +
                $"{(!result.CallRecorded ? "no se pudo grabar" : result.CallPeak > 0.004 ? "se oyó sonido" : "grabó, pero no sonaba nada (reproduce algo durante la prueba)")}.",
            };
            lines.AddRange(result.Warnings.Select(w => "Aviso: " + w));
            var ok = result.VideoPath is not null && result.MicRecorded && result.CallRecorded;
            return (new(ok, ok ? "La grabación de prueba se completó." : "La grabación de prueba tuvo problemas.",
                string.Join(Environment.NewLine, lines), result.VideoPath), result);
        }
        catch (Exception ex) { return (new(false, "No se pudo hacer la grabación de prueba.", ex.Message), null); }
    }
}

/// <summary>Localiza el comando «claude» (Claude Code) instalado por el usuario.</summary>
public static class ClaudeCli
{
    public static string? Find()
    {
        var overridePath = Environment.GetEnvironmentVariable("ACTA_CLAUDE_EXE");
        if (overridePath is not null) return File.Exists(overridePath) ? overridePath : null;
        var native = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
        if (File.Exists(native)) return native;
        return MediaTools.FindInPath("claude.exe") ?? MediaTools.FindInPath("claude.cmd");
    }
}
