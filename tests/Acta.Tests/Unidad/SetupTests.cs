using Acta.Core.Ai;
using Acta.Core.Setup;

namespace Acta.Tests.Unidad;

/// <summary>Diagnóstico de la primera ejecución cuando Ollama no está (o está instalado pero apagado).</summary>
[Collection("Ollama")]
[Trait(Categories.Trait, Categories.Unit)]
public class SetupTests : IDisposable
{
    private readonly string? _previous = Environment.GetEnvironmentVariable("ACTA_OLLAMA_EXE");
    public void Dispose() => Environment.SetEnvironmentVariable("ACTA_OLLAMA_EXE", _previous);

    [Fact]
    public async Task Sin_Ollama_ofrece_instalarlo_y_deja_terminar()
    {
        using var app = new ExampleApp(); // Ollama apuntando a un puerto cerrado
        Environment.SetEnvironmentVariable("ACTA_OLLAMA_EXE", Path.Combine(app.Env.Root, "no-existe", "ollama.exe"));

        var items = await app.Services.Setup.RunAsync();

        var ollama = items.Single(i => i.Id == "ollama");
        Assert.Equal(CheckState.Missing, ollama.State);
        Assert.False(ollama.Required);
        Assert.Contains("Sin Ollama", ollama.Features); // dice qué función depende de él y qué pasa sin él
        var install = ollama.Actions.Single(a => a.Id == "instalar-ollama");
        Assert.Equal(ActionKind.Install, install.Kind);
        Assert.StartsWith("https://ollama.com/", install.Url);
        Assert.NotEmpty(install.Steps!);
        Assert.Contains(ollama.Actions, a => a.Kind == ActionKind.Open && a.Url == "https://ollama.com/download/windows");

        var model = items.Single(i => i.Id == "modelo-chat");
        Assert.Equal(CheckState.Missing, model.State);
        Assert.Contains("Se comprobará cuando Ollama responda", model.Detail);

        // Lo indispensable está: se puede terminar aunque falte lo opcional.
        Assert.All(items.Where(i => i.Required), i => Assert.True(i.State is CheckState.Ok or CheckState.Warning, $"{i.Id}: {i.Detail}"));
        Assert.True(SetupService.CanFinish(items));

        // Sin modelo, la prueba funcional lo dice en vez de fallar con un error técnico.
        var test = await app.Services.Setup.TestOllamaAsync();
        Assert.False(test.Ok);
    }

    [Fact]
    public async Task Ollama_instalado_pero_apagado_ofrece_iniciarlo()
    {
        using var app = new ExampleApp();
        var fake = Path.Combine(app.Env.Root, "ollama.exe");
        File.WriteAllText(fake, "");
        Environment.SetEnvironmentVariable("ACTA_OLLAMA_EXE", fake);

        var ollama = (await app.Services.Setup.RunAsync()).Single(i => i.Id == "ollama");

        Assert.Equal(CheckState.Warning, ollama.State);
        Assert.Contains("no responde", ollama.Detail);
        Assert.Equal("iniciar-ollama", Assert.Single(ollama.Actions).Id);
    }

    [Fact]
    public async Task Sin_carpeta_de_trabajo_no_se_puede_terminar()
    {
        using var env = new TestEnvironment();
        env.Settings.Update(s => { s.WorkFolder = null; s.OllamaUrl = "http://127.0.0.1:9"; });
        using var services = new Acta.Core.ActaServices(env.Paths.Root);

        var items = await services.Setup.RunAsync();

        Assert.Equal(CheckState.Missing, items.Single(i => i.Id == "carpeta-trabajo").State);
        Assert.False(SetupService.CanFinish(items));
    }

    [Theory]
    [InlineData(4, "gemma3:1b")]
    [InlineData(8, "llama3.2:3b")]
    [InlineData(12, "gemma3:4b")]
    [InlineData(16, "qwen2.5:7b")]
    [InlineData(32, "qwen2.5:7b")]
    [InlineData(64, "gemma3:12b")]
    public void Recomienda_un_modelo_segun_la_memoria_y_ofrece_mas_ligeros(double ramGb, string expected)
    {
        var recommended = ModelAdvisor.Recommend(ramGb);
        Assert.Equal(expected, recommended.Name);
        Assert.All(ModelAdvisor.LighterThan(recommended), m => Assert.True(m.SizeGb < recommended.SizeGb));
    }
}
