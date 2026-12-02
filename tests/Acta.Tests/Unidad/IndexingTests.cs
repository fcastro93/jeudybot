using System.Security.Cryptography;
using Acta.Core.Data;
using Acta.Core.Indexing;

namespace Acta.Tests.Unidad;

[Trait(Categories.Trait, Categories.Unit)]
public class IndexingTests
{
    private static Dictionary<string, string> Snapshot(string folder) =>
        Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(
            f => Path.GetRelativePath(folder, f),
            f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))) + "|" + File.GetLastWriteTimeUtc(f).Ticks);

    [Fact]
    public async Task Indexa_el_proyecto_ficticio_sin_tocar_la_carpeta_de_trabajo()
    {
        using var app = new ExampleApp();
        var before = Snapshot(app.Env.WorkFolder);

        var stats = await app.Services.Indexer.StartAsync(app.Env.WorkFolder, watch: false);

        Assert.Equal(9, stats.Total);
        Assert.Equal(0, stats.Failed);
        var files = app.Services.Indexer.Files();
        Assert.Single(files, f => f.Kind == FileKind.Context);
        Assert.Equal(3, files.Count(f => f.Kind == FileKind.Journal));
        Assert.Equal(3, files.Count(f => f.Kind == FileKind.Document));
        Assert.Equal(2, files.Count(f => f.Kind == FileKind.Deliverable));

        // La carpeta de trabajo es de solo lectura: ni un archivo nuevo, cambiado o borrado.
        Assert.Equal(before, Snapshot(app.Env.WorkFolder));
    }

    [Fact]
    public async Task Lee_los_metadatos_de_la_bitacora()
    {
        using var app = await new ExampleApp().IndexAsync();
        var entry = app.Services.Indexer.FileByPath(".bitacora/2026-11-16-informe-punto-a.md")!;
        Assert.Equal("T-001", entry.Meta.TaskKey);
        Assert.Equal("Informe trimestral para Ana Morales", entry.Meta.TaskTitle);
        Assert.Equal("Ana Morales", entry.Meta.Client);
        Assert.Equal("Portal de facturación", entry.Meta.Project);
        Assert.Equal("7c1d2e3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f", entry.Meta.SessionId);

        var incident = app.Services.Indexer.FileByPath(".bitacora/2026-11-24-incidente-facturas-duplicadas.md")!;
        Assert.Equal("INC-204", incident.Meta.Incident);
        Assert.Null(incident.Meta.SessionId);
    }

    [Fact]
    public void Reconoce_metadatos_en_linea_sin_encabezado_yaml()
    {
        var doc = TextExtraction.ExtractMarkdown("""
            # Ajuste de precios

            **Tarea:** T-077
            **Cliente:** Ferretería El Tornillo
            Sesión de Claude Code: `ABCDEF12-3456-4789-8abc-def012345678`

            ## Solicitud
            Subir los precios un 3 %.

            ## Cambios realizados
            Se actualizó la lista.

            ## Motivo
            Subió el costo del proveedor.
            """);
        Assert.Equal("T-077", doc.Meta.TaskKey);
        Assert.Equal("Ferretería El Tornillo", doc.Meta.Client);
        Assert.Equal("abcdef12-3456-4789-8abc-def012345678", doc.Meta.SessionId);
        Assert.Equal(ChunkClass.Requested, doc.Chunks.Single(c => c.Locator.Contains("Solicitud")).Class);
        Assert.Equal(ChunkClass.Done, doc.Chunks.Single(c => c.Locator.Contains("Cambios")).Class);
        Assert.Equal(ChunkClass.Reason, doc.Chunks.Single(c => c.Locator.Contains("Motivo")).Class);
    }

    [Fact]
    public async Task Busca_con_cita_de_seccion_y_de_pagina()
    {
        using var app = await new ExampleApp().IndexAsync();

        var hit = app.Services.Search.Search("¿Qué cambió en el punto A?", new SearchScope { PreferClass = ChunkClass.Done }, 5)[0];
        Assert.Equal(".bitacora/2026-11-16-informe-punto-a.md", hit.FilePath);
        Assert.Equal("sección «Qué se hizo»", hit.Chunk.Locator);
        Assert.Equal(ChunkClass.Done, hit.Chunk.Class);

        // PDF: la cita lleva la página.
        var pdf = app.Services.Search.Search("clientes con más de 60 días de atraso morosidad", null, 5)
            .First(h => h.FilePath == "entregables/informe-trimestral-v2.pdf");
        Assert.Equal(3, pdf.Chunk.Page);
        Assert.Equal("entregables/informe-trimestral-v2.pdf, p. 3", pdf.Citation);

        // Texto plano: la cita lleva las líneas. La búsqueda ignora tildes.
        var txt = app.Services.Search.Search("conciliacion dos dias por semana", null, 5).First(h => h.FilePath == "documentos/minuta-kickoff.txt");
        Assert.StartsWith("línea", txt.Chunk.Locator);
    }

    [Fact]
    public async Task Actualiza_el_indice_al_anadir_modificar_y_borrar()
    {
        using var app = await new ExampleApp().IndexAsync();
        var indexer = app.Services.Indexer;
        var search = app.Services.Search;
        var file = Path.Combine(app.Env.WorkFolder, "documentos", "nota-proveedores.md");

        File.WriteAllText(file, "# Proveedores\n\nEl proveedor Maderas Quetzal entrega los jueves.");
        var added = await indexer.ScanAsync();
        Assert.Equal(1, added.Added);
        Assert.Contains(search.Search("Maderas Quetzal", null, 5), h => h.FilePath == "documentos/nota-proveedores.md");

        File.WriteAllText(file, "# Proveedores\n\nEl proveedor Aceros Tucán entrega los martes y pide pago anticipado.");
        var updated = await indexer.ScanAsync();
        Assert.Equal(1, updated.Updated);
        Assert.Empty(search.Search("Quetzal", null, 5));
        Assert.Contains(search.Search("Aceros Tucán", null, 5), h => h.FilePath == "documentos/nota-proveedores.md");

        File.Delete(file);
        var removed = await indexer.ScanAsync();
        Assert.Equal(1, removed.Removed);
        Assert.Empty(search.Search("Aceros Tucán", null, 5));
        Assert.Null(indexer.FileByPath("documentos/nota-proveedores.md"));
    }

    [Fact]
    public async Task El_vigilante_detecta_un_archivo_nuevo_sin_pedirlo()
    {
        using var app = new ExampleApp();
        var indexed = new TaskCompletionSource();
        await app.Services.Indexer.StartAsync(app.Env.WorkFolder, watch: true);
        app.Services.Indexer.Indexed += s => { if (s.Added > 0) indexed.TrySetResult(); };

        File.WriteAllText(Path.Combine(app.Env.WorkFolder, ".bitacora", "2026-12-01-nueva.md"), "# Entrada nueva\n\n## Qué se hizo\nSe probó el vigilante de archivos Colibrí.");
        var done = await Task.WhenAny(indexed.Task, Task.Delay(10_000, TestContext.Current.CancellationToken));
        Assert.Same(indexed.Task, done);
        Assert.NotEmpty(app.Services.Search.Search("vigilante Colibrí", null, 3));
    }

    [Fact]
    public async Task Relaciona_la_tarea_con_su_bitacora_documentos_y_entregables()
    {
        using var app = await new ExampleApp().IndexAsync();
        var (report, incident) = app.ImportTasks();

        Assert.Equal("Informe trimestral para Ana Morales", report.Title);
        Assert.Equal("Ana Morales", report.Client);
        Assert.Equal("INC-204", incident.Incident);
        // Una segunda importación no duplica.
        Assert.Empty(app.Services.Indexer.SuggestTasksFromJournal(app.Services.Tasks.All()));

        var files = app.Services.Indexer.FilesForTask(report).Select(f => f.Path).ToList();
        Assert.Contains(".bitacora/2026-11-16-informe-punto-a.md", files);
        Assert.Contains(".bitacora/2026-11-20-informe-punto-b.md", files);
        Assert.Contains("documentos/requisitos-informe.md", files);
        Assert.Contains("entregables/informe-trimestral-v2.pdf", files);
        Assert.DoesNotContain(".bitacora/2026-11-24-incidente-facturas-duplicadas.md", files);

        // La sesión de Claude Code es la de la entrada más reciente de la tarea.
        Assert.Equal("2b9f6a10-3c4d-4e5f-9a6b-7c8d9e0f1a2b", app.Services.Indexer.SessionForTask(report)!.Value.SessionId);
        Assert.Null(app.Services.Indexer.SessionForTask(incident));
    }

    [Fact]
    public void Un_pdf_sin_texto_se_marca_como_no_buscable()
    {
        using var env = new TestEnvironment();
        // PDF mínimo con una página vacía (como un escaneo sin OCR).
        var pdf = "%PDF-1.4\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj\n3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]>>endobj\nxref\n0 4\n0000000000 65535 f \n0000000009 00000 n \n0000000052 00000 n \n0000000101 00000 n \ntrailer<</Size 4/Root 1 0 R>>\nstartxref\n164\n%%EOF";
        var file = Path.Combine(env.WorkFolder, "escaneado.pdf");
        File.WriteAllText(file, pdf);
        var doc = TextExtraction.Extract(file);
        Assert.Empty(doc.Chunks);
        Assert.Contains("no tiene texto extraíble", doc.Warning);
    }
}
