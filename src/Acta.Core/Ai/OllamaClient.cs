using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Acta.Core.Ai;

public sealed record OllamaModel(string Name, long Bytes, string? ParameterSize);

public sealed record ChatTurn(string Role, string Content);

public sealed record PullProgress(string Status, long Completed, long Total)
{
    public double? Fraction => Total > 0 ? Completed / (double)Total : null;
}

/// <summary>Cliente del servidor local de Ollama (http://127.0.0.1:11434 por defecto).</summary>
public sealed class OllamaClient
{
    private readonly SettingsStore _settings;
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public OllamaClient(SettingsStore settings) => _settings = settings;

    private string Base => _settings.Current.OllamaUrl.TrimEnd('/');

    // ---------- Instalación y servicio ----------

    /// <summary>Ruta de ollama.exe si está instalado (instalador oficial o PATH).</summary>
    public static string? FindExe()
    {
        var overridePath = Environment.GetEnvironmentVariable("ACTA_OLLAMA_EXE");
        if (overridePath is not null) return File.Exists(overridePath) ? overridePath : null;
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama.exe");
        if (File.Exists(local)) return local;
        return Capture.MediaTools.FindInPath("ollama.exe");
    }

    public async Task<string?> VersionAsync(CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            var json = await _http.GetFromJsonAsync<JsonObject>($"{Base}/api/version", cts.Token);
            return json?["version"]?.GetValue<string>();
        }
        catch { return null; }
    }

    public async Task<bool> IsRunningAsync(CancellationToken ct = default) => await VersionAsync(ct) is not null;

    /// <summary>Arranca el servidor de Ollama si está instalado pero no responde.</summary>
    public async Task<bool> TryStartAsync(CancellationToken ct = default)
    {
        if (await IsRunningAsync(ct)) return true;
        var exe = FindExe();
        if (exe is null) return false;
        try
        {
            // Con el shell y oculto: el servidor sigue vivo por su cuenta y no hereda la salida de este proceso.
            Process.Start(new ProcessStartInfo(exe, "serve") { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
        }
        catch (Exception ex)
        {
            Log.Warn($"No se pudo iniciar Ollama: {ex.Message}");
            return false;
        }
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(500, ct);
            if (await IsRunningAsync(ct)) return true;
        }
        return false;
    }

    // ---------- Modelos ----------

    public async Task<List<OllamaModel>> ModelsAsync(CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        var json = await _http.GetFromJsonAsync<JsonObject>($"{Base}/api/tags", cts.Token);
        var list = new List<OllamaModel>();
        foreach (var m in json?["models"]?.AsArray() ?? [])
        {
            var name = m?["name"]?.GetValue<string>();
            if (name is null) continue;
            list.Add(new OllamaModel(name, m?["size"]?.GetValue<long>() ?? 0, m?["details"]?["parameter_size"]?.GetValue<string>()));
        }
        return list;
    }

    /// <summary>Tamaño de descarga de un modelo según el registro oficial de Ollama (null si no se puede saber).</summary>
    public async Task<long?> RemoteSizeAsync(string model, CancellationToken ct = default)
    {
        try
        {
            var parts = model.Split(':', 2);
            var repo = parts[0].Contains('/') ? parts[0] : "library/" + parts[0];
            var tag = parts.Length > 1 ? parts[1] : "latest";
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://registry.ollama.ai/v2/{repo}/manifests/{tag}");
            req.Headers.Accept.ParseAdd("application/vnd.docker.distribution.manifest.v2+json");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var resp = await _http.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            long total = 0;
            foreach (var layer in json?["layers"]?.AsArray() ?? []) total += layer?["size"]?.GetValue<long>() ?? 0;
            return total > 0 ? total : null;
        }
        catch { return null; }
    }

    /// <summary>Descarga un modelo con el propio Ollama, informando del avance. Se puede cancelar.</summary>
    public async Task PullAsync(string model, IProgress<PullProgress>? progress, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/api/pull")
        {
            Content = JsonContent.Create(new { model, stream = true }),
        };
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(ct));
        // El total es la suma de capas; Ollama informa capa por capa.
        var layers = new Dictionary<string, (long Done, long Total)>();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) continue;
            var json = JsonNode.Parse(line);
            if (json?["error"]?.GetValue<string>() is { } error) throw new InvalidOperationException(error);
            var status = json?["status"]?.GetValue<string>() ?? "";
            if (json?["digest"]?.GetValue<string>() is { } digest)
                layers[digest] = (json["completed"]?.GetValue<long>() ?? 0, json["total"]?.GetValue<long>() ?? 0);
            progress?.Report(new PullProgress(status, layers.Values.Sum(l => l.Done), layers.Values.Sum(l => l.Total)));
        }
    }

    // ---------- Conversación ----------

    private object BuildChatBody(string model, IEnumerable<ChatTurn> messages, bool stream, bool json, double temperature, int? maxTokens) => new
    {
        model,
        stream,
        format = json ? "json" : null,
        think = false,
        messages = messages.Select(m => new { role = m.Role, content = m.Content }),
        options = new { temperature, num_ctx = 8192, num_predict = maxTokens ?? 900 },
    };

    private static readonly JsonSerializerOptions BodyJson = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Respuesta en streaming; <paramref name="onToken"/> recibe cada trozo de texto.</summary>
    public async Task<string> ChatAsync(string model, IEnumerable<ChatTurn> messages, Action<string>? onToken = null,
        double temperature = 0.2, int? maxTokens = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/api/chat")
        {
            Content = JsonContent.Create(BuildChatBody(model, messages, true, false, temperature, maxTokens), options: BodyJson),
        };
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Ollama respondió {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync(ct)}");
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(ct));
        var sb = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) continue;
            var json = JsonNode.Parse(line);
            if (json?["error"]?.GetValue<string>() is { } error) throw new InvalidOperationException(error);
            var piece = json?["message"]?["content"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(piece))
            {
                sb.Append(piece);
                onToken?.Invoke(piece);
            }
            if (json?["done"]?.GetValue<bool>() == true) break;
        }
        return StripThinking(sb.ToString());
    }

    /// <summary>Pide una respuesta en JSON y la deserializa. Devuelve null si el modelo no produjo JSON válido.</summary>
    public async Task<T?> JsonAsync<T>(string model, string system, string user, int maxTokens = 1200, CancellationToken ct = default) where T : class
    {
        ChatTurn[] messages = [new("system", system), new("user", user)];
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/api/chat")
        {
            Content = JsonContent.Create(BuildChatBody(model, messages, false, true, 0.1, maxTokens), options: BodyJson),
        };
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Ollama respondió {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync(ct)}");
        var body = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        var content = StripThinking(body?["message"]?["content"]?.GetValue<string>() ?? "");
        var start = content.IndexOf('{');
        var end = content.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try { return JsonSerializer.Deserialize<T>(content[start..(end + 1)], Data.JsonDefaults.Options); }
        catch (JsonException ex)
        {
            Log.Warn($"El modelo devolvió JSON no válido: {ex.Message}");
            return null;
        }
    }

    public static string StripThinking(string text) =>
        Regex.Replace(text, @"<think>.*?</think>", "", RegexOptions.Singleline).Trim();
}

public sealed record ChatModelOption(string Name, double SizeGb, int MinRamGb, string Label, string Description);

/// <summary>Elige el modelo de chat según la memoria del equipo y lo que ya esté descargado.</summary>
public static class ModelAdvisor
{
    /// <summary>Modelos del catálogo oficial de Ollama que responden bien en español, de más ligero a más capaz.</summary>
    public static readonly ChatModelOption[] Catalog =
    [
        new("gemma3:1b", 0.8, 4, "Muy ligero", "Para equipos con poca memoria; respuestas simples."),
        new("llama3.2:3b", 2.0, 8, "Ligero", "Rápido; suficiente para consultas cortas."),
        new("gemma3:4b", 3.3, 12, "Equilibrado", "Buen español y buena velocidad en equipos de 12–16 GB."),
        new("qwen2.5:7b", 4.7, 16, "Capaz", "Mejor para resumir reuniones y redactar mensajes."),
        new("gemma3:12b", 8.1, 48, "Muy capaz", "La mejor redacción local; sin tarjeta gráfica dedicada es lento, por eso solo se recomienda con 48 GB o más."),
    ];

    private static bool IsChatModel(string name)
    {
        var n = name.ToLowerInvariant();
        return !(n.Contains("embed") || n.Contains("bge-") || n.Contains("minilm") || n.Contains("rerank") || n.Contains("whisper"));
    }

    /// <summary>¿Cabe razonablemente en memoria? (el archivo no debe pasar de la mitad de la RAM).</summary>
    public static bool Fits(long bytes, double ramGb) => bytes / 1e9 <= Math.Max(1.0, ramGb * 0.5);

    /// <summary>El mejor de los modelos ya instalados que cabe en este equipo, o null si ninguno sirve.</summary>
    public static OllamaModel? BestInstalled(IEnumerable<OllamaModel> installed, double ramGb) =>
        installed.Where(m => IsChatModel(m.Name) && Fits(m.Bytes, ramGb)).OrderByDescending(m => m.Bytes).FirstOrDefault();

    /// <summary>Modelo que se recomienda descargar para este equipo.</summary>
    public static ChatModelOption Recommend(double ramGb) =>
        Catalog.Reverse().FirstOrDefault(m => ramGb >= m.MinRamGb - 0.5) ?? Catalog[0];

    /// <summary>Opciones más ligeras que la recomendada, por si el usuario prefiere ahorrar memoria o descarga.</summary>
    public static List<ChatModelOption> LighterThan(ChatModelOption option) =>
        Catalog.Where(m => m.SizeGb < option.SizeGb).Reverse().ToList();
}
