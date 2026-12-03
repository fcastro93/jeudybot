using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Acta.App.Views;
using Acta.Core;
using Acta.Core.Assistant;
using Acta.Core.Data;
using Acta.Core.Tasks;

namespace Acta.App;

/// <summary>
/// Modo de desarrollo («Acta.exe --capturas carpeta»): monta los datos ficticios en la carpeta de
/// datos actual (usa ACTA_DATOS para no tocar los reales), recorre las pantallas, guarda una imagen
/// PNG de cada una y sale. Sirve para revisar la interfaz sin abrirla a mano.
/// </summary>
public static class DevCapture
{
    public static async Task RunAsync(App app, ActaServices s, string folder)
    {
        Dialogs.Silent = true;
        try
        {
            Directory.CreateDirectory(folder);
            var examples = DemoSeeder.FindExamples() ?? throw new InvalidOperationException("No se encontró la carpeta «ejemplos» del repositorio.");
            await DemoSeeder.SeedAsync(s, examples);
            s.Settings.Update(x => x.SpeakAnswers = false);

            var main = new MainWindow(s) { WindowState = WindowState.Normal, Width = 1440, Height = 900, Left = 0, Top = 0, ShowActivated = false };
            app.MainWindow = main;
            main.Show();
            await Task.Delay(1500);
            var n = 0;
            async Task Shot(string name, Window? window = null)
            {
                await Task.Delay(350);
                await SaveAsync(window ?? main, Path.Combine(folder, $"{++n:00}-{name}.png"));
            }

            await Shot("tablero");
            var report = s.Tasks.GetByKey("T-001")!;
            main.OpenTask(report.Id);
            await Shot("tarea");

            // Chat: consulta, repregunta con razón documentada y repregunta sin razón (ofrece Claude).
            var thread = s.Chat.ThreadFor(report.Id);
            if (s.Chat.Messages(thread.Id).Count == 0)
            {
                foreach (var q in new[] { "¿Qué cambió en el punto B?", "¿Por qué se hizo así?" })
                {
                    s.Assistant.Send(thread.Id, q, q.StartsWith("¿Por") ? "voz" : "texto");
                    await s.Assistant.WhenIdleAsync();
                }
            }
            main.Chat.Reload();
            await Shot("chat-consulta");

            // Cambio de estado dicho en el chat (se deshace enseguida para no alterar el resto de capturas).
            var (_, changed) = s.Assistant.Send(thread.Id, "esto ya está bloqueado", "voz");
            await s.Assistant.WhenIdleAsync();
            var twins = new[] { "EV-9: Captura de la pantalla de retención", "EV-9: Captura del panel de alertas" }
                .Select(title => s.Tasks.Save(new TaskItem { Title = title })).ToList();
            s.Assistant.Send(thread.Id, "el EV-9 ya está terminado");
            await s.Assistant.WhenIdleAsync();
            main.Chat.Reload();
            await Shot("chat-cambio-de-estado");
            s.Assistant.UndoTaskAction(changed.Id);
            foreach (var id in twins) s.Tasks.Delete(id);
            s.Chat.ClearThread(thread.Id);

            // Una respuesta con formato: negritas, lista, tabla estrecha y tabla ancha (que en el chat va por fichas).
            const string formatted = """
                Lo último que respondió Claude (03/12/2026 13:04) [1]:

                Quedan **cuatro puntos** abiertos del informe; el resto ya tiene evidencia.

                1. **EV-2.1.a y EV-2.1.b:** falta el acuse firmado de cada responsable.
                2. **EV-2.2:** falta la captura del panel con los seis campos.
                   - el panel de `alertas` ya está exportado
                3. **EV-4.2.1.a:** el análisis debe quedar aprobado.

                | Punto | Estado | Qué falta |
                |-------|--------|-----------|
                | EV-2.1.a | En proceso | Acuse firmado de cada responsable |
                | EV-2.2 | Pendiente | Captura del panel |

                | Punto | Entregable | Estado | Responsable | Evidencia |
                |-------|------------|--------|-------------|-----------|
                | EV-4.2.1.a | Sí | En proceso | Ana | Acta de aprobación del análisis |
                | EV-6.3.a | No | Pendiente | Luis | Lista de accesos de administración |

                Es un resumen: pulsa la fuente para ver o escuchar la respuesta completa.
                """;
            s.Chat.Add(new ChatMessage { ThreadId = thread.Id, Role = "usuario", Text = "¿Qué fue lo último que respondió Claude?", Via = "voz" });
            s.Chat.Add(new ChatMessage { ThreadId = thread.Id, Role = "asistente", Kind = MessageKind.Answer, State = MessageState.Ready, Text = formatted });
            main.Chat.Reload();
            await Shot("chat-respuesta-con-formato");
            var whole = new TextDialog("Conversación con Claude Code", "Conversación con Claude Code «Evidencias del informe», respuesta del 03/12/2026 13:04", formatted + "\n\n## Detalle\n\n> Nota: los nombres son de ejemplo.\n\n```\ndotnet test --filter Unidad\n```", main);
            whole.Show();
            await Shot("respuesta-completa-de-claude", whole);
            whole.Close();
            s.Chat.ClearThread(thread.Id);
            foreach (var q in new[] { "¿Qué cambió en el punto B?", "¿Por qué se hizo así?" })
            {
                s.Assistant.Send(thread.Id, q, q.StartsWith("¿Por") ? "voz" : "texto");
                await s.Assistant.WhenIdleAsync();
            }

            var answer = s.Chat.Messages(thread.Id).Last(m => m.Kind == MessageKind.Answer);
            var consult = new ClaudeConsultDialog(s, report, "¿Por qué se movieron los mayoristas a la fase 3?", answer.Data<AnswerData>(), main);
            consult.Show();
            await Shot("consultar-claude", consult);
            consult.Close();

            s.Chat.ClearThread(thread.Id);
            s.Assistant.Send(thread.Id, "Prepárame un mensaje para mi jefe sobre A, B y C. Incluye lo que acordamos sobre B y la captura donde se mostró el error.");
            await s.Assistant.WhenIdleAsync();
            main.Chat.Reload();
            await Shot("chat-borrador");
            var draftMessage = s.Chat.Messages(thread.Id).Last(m => m.Kind == MessageKind.Draft);
            var draftDialog = new DraftDialog(main, draftMessage, draftMessage.Data<DraftData>()!, main);
            draftDialog.Show();
            await Shot("borrador-con-referencias", draftDialog);
            draftDialog.Close();

            s.Chat.ClearThread(thread.Id);
            s.Assistant.Send(thread.Id, "¿Qué se dijo sobre el banco?");
            await s.Assistant.WhenIdleAsync();
            s.Assistant.Send(thread.Id, "Dame el clip de cuando se mostró el error de facturas duplicadas");
            await s.Assistant.WhenIdleAsync();
            main.Chat.Reload();
            await Shot("chat-extractos-y-clip");
            s.Chat.ClearThread(thread.Id);

            var tasks = s.Tasks.All();
            var draft = DictationParser.ParseWithRules("Crea una tarea para revisar el informe del cliente Ana el viernes", tasks, null, DateOnly.FromDateTime(DateTime.Today));
            var draftTask = new TaskDraftDialog(s, draft, tasks, main, "Esto es lo que entendí");
            draftTask.Show();
            await Shot("dictado-lo-que-entendi", draftTask);
            draftTask.Close();

            TaskSuggestion Suggest(string title, string status, string source, string section, string? key = null) =>
                new(new TaskItem { Title = title, Status = status, Key = key }, source, section);
            var suggestions = new TaskSuggestionsDialog(
            [
                Suggest("10.4.1: Revisión diaria de alertas", TaskState.Pending, "contexto-proyecto.md", "4. Controles"),
                Suggest("10.5.1: Retención de registros por 12 meses", TaskState.Pending, "contexto-proyecto.md", "4. Controles"),
                Suggest("10.2.1: Registros de auditoría habilitados", TaskState.Done, "contexto-proyecto.md", "4. Controles"),
                Suggest("Documentar el procedimiento de revisión diaria", TaskState.Pending, "contexto-proyecto.md", "6. Próximos pasos"),
                Suggest("Capturar la pantalla de retención de registros", TaskState.Pending, ".bitacora/2026-12-02_entrada-inicial.md", "Pendientes", "EV-12"),
                Suggest("Solicitar acceso de lectura al sistema de registro", TaskState.Done, ".bitacora/2026-12-02_entrada-inicial.md", "Pendientes"),
            ], main, "Evidencias de auditoría", 30);
            suggestions.Show();
            await Shot("tareas-encontradas-en-la-bitacora", suggestions);
            suggestions.Close();

            var loose = s.Tasks.All().Where(t => t.ParentId is null).ToList();
            var join = new GroupTasksDialog(loose, s.Tasks.All(), main, "Portal de facturación");
            join.Show();
            await Shot("unir-tareas", join);
            join.Close();

            // Reuniones.
            main.Navigate("reuniones");
            await Shot("reuniones");
            var recorded = s.Meetings.All().First(m => m.Status == MeetingStatus.Recorded);
            main.OpenMeeting(recorded.Id);
            await Shot("reunion-transcripcion");
            foreach (var tab in new[] { "capturas", "resumen", "espacio" })
            {
                main.MeetingsPanel.ShowRecordedTab(tab);
                await Shot("reunion-" + tab);
            }
            var share = new ShareMeetingDialog(main, recorded, main);
            share.Show();
            await Shot("analizar-con-claude", share);
            share.Close();

            var prepared = s.Meetings.All().First(m => m.Status == MeetingStatus.Prepared);
            main.OpenMeeting(prepared.Id);
            await Shot("reunion-preparada");
            var edit = new MeetingEditDialog(main, prepared, main);
            edit.Show();
            await Shot("editar-reunion", edit);
            edit.Close();

            foreach (var section in new[] { "dispositivos", "asistente", "carpetas", "diagnostico" })
            {
                main.OpenSettings(section);
                await Task.Delay(section is "diagnostico" or "asistente" ? 6000 : 1200);
                await Shot("ajustes-" + section);
            }

            // Asistente de primera ejecución (sin pulsar nada que descargue).
            var setup = new SetupWindow(s) { Left = 0, Top = 0, ShowActivated = false };
            setup.Show();
            for (var step = 0; step < 5; step++)
            {
                setup.GoToStep(step);
                await Task.Delay(step is 1 or 4 ? 6000 : 1200);   // el diagnóstico y el resumen comprueban el equipo
                await Shot($"asistente-paso-{step + 1}", setup);
            }
            setup.Close();
        }
        catch (Exception ex)
        {
            Log.Error("Capturas de desarrollo", ex);
            File.WriteAllText(Path.Combine(folder, "error.txt"), ex.ToString());
        }
        app.Shutdown();
    }

    public static async Task SaveAsync(Window window, string file)
    {
        await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        var root = (FrameworkElement)window.Content;
        var dpi = VisualTreeHelper.GetDpi(window);
        var bitmap = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawRectangle(window.Background ?? Brushes.White, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        bitmap.Render(visual);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        await using var stream = File.Create(file);
        encoder.Save(stream);
    }
}
