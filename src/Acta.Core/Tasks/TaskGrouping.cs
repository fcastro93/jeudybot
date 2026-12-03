using Acta.Core.Data;
using Acta.Core.Indexing;

namespace Acta.Core.Tasks;

/// <summary>
/// Reúne varias tareas como pasos (subtareas) de una sola: al añadir las que se encontraron en la
/// carpeta de trabajo, o al unir las que ya estaban sueltas en el tablero.
/// </summary>
public static class TaskGrouping
{
    /// <summary>La tarea principal con ese título (o clave); si no existe, se crea.</summary>
    public static TaskItem FindOrCreateParent(TaskRepository repo, string? title, string? key = null, IEnumerable<TaskItem>? children = null)
    {
        var all = repo.All();
        var parent = (string.IsNullOrWhiteSpace(key) ? null : all.FirstOrDefault(t => string.Equals(t.Key?.Trim(), key.Trim(), StringComparison.OrdinalIgnoreCase)))
                     ?? (string.IsNullOrWhiteSpace(title) ? null : all.FirstOrDefault(t => t.ParentId is null && SpanishText.Normalize(t.Title) == SpanishText.Normalize(title.Trim())));
        if (parent is not null) return parent.ParentId is { } up && repo.Get(up) is { } top ? top : parent;

        // La tarea nueva hereda el cliente, proyecto e incidente que compartan todos sus pasos.
        var items = children?.ToList() ?? [];
        static string? Shared(IEnumerable<string?> values)
        {
            var distinct = values.Select(v => string.IsNullOrWhiteSpace(v) ? null : v.Trim()).Distinct().ToList();
            return distinct.Count == 1 ? distinct[0] : null;
        }
        parent = new TaskItem
        {
            Key = string.IsNullOrWhiteSpace(key) ? null : key.Trim(),
            Title = string.IsNullOrWhiteSpace(title) ? key!.Trim() : title.Trim(),
            Client = Shared(items.Select(t => t.Client)), Project = Shared(items.Select(t => t.Project)), Incident = Shared(items.Select(t => t.Incident)),
            Status = items.Count > 0 && items.All(t => t.Status == TaskState.Done) ? TaskState.Done
                : items.Any(t => t.Status is TaskState.Done or TaskState.InProgress) ? TaskState.InProgress : TaskState.Pending,
        };
        repo.Save(parent);
        return parent;
    }

    /// <summary>Deja las tareas como pasos de la principal. Las subtareas que tuvieran pasan también a la principal (solo hay un nivel).</summary>
    public static int MoveUnder(TaskRepository repo, TaskItem parent, IEnumerable<TaskItem> items)
    {
        var moved = 0;
        foreach (var item in items)
        {
            if (item.Id == parent.Id) continue;
            if (item.Id != 0)
                foreach (var child in repo.Children(item.Id))
                {
                    child.ParentId = parent.Id;
                    repo.Save(child);
                }
            item.ParentId = parent.Id;
            repo.Save(item);
            moved++;
        }
        return moved;
    }

    /// <summary>
    /// Reúne bajo la tarea principal las tareas que ya se habían añadido sueltas desde la carpeta de trabajo,
    /// y de paso les deja el título legible si el que tenían era la ruta de un archivo. No cambia su estado.
    /// </summary>
    public static int Adopt(TaskRepository repo, TaskItem parent, IEnumerable<(TaskItem Task, string Title, string Source)> alreadyAdded)
    {
        var loose = new List<TaskItem>();
        foreach (var (task, title, _) in alreadyAdded)
        {
            if (task.Id == parent.Id || task.ParentId is not null || repo.Get(task.Id) is not { ParentId: null } fresh) continue;
            if ((fresh.Title.Contains('\\') || fresh.Title.Contains('/')) && fresh.Title.Length > title.Length && !string.IsNullOrWhiteSpace(title)) fresh.Title = title;
            loose.Add(fresh);
        }
        return MoveUnder(repo, parent, loose);
    }

    /// <summary>
    /// Añade al tablero las tareas elegidas. Con <paramref name="groupTitle"/> entran todas como pasos de esa
    /// tarea; sin él, las que la bitácora anota dentro de una tarea («tarea: T-001») entran como pasos de ella
    /// y las demás, sueltas.
    /// </summary>
    public static int Import(TaskRepository repo, IReadOnlyList<TaskSuggestion> chosen, string? groupTitle = null)
    {
        if (chosen.Count == 0) return 0;
        if (!string.IsNullOrWhiteSpace(groupTitle))
        {
            var tasks = chosen.Select(x => x.Task).ToList();
            return MoveUnder(repo, FindOrCreateParent(repo, groupTitle, null, tasks), tasks);
        }
        foreach (var x in chosen.Where(x => x.ParentKey is null && x.ParentTitle is null)) repo.Save(x.Task);
        foreach (var group in chosen.Where(x => x.ParentKey is not null || x.ParentTitle is not null).GroupBy(x => (x.ParentKey, x.ParentTitle)))
        {
            var tasks = group.Select(x => x.Task).ToList();
            MoveUnder(repo, FindOrCreateParent(repo, group.Key.ParentTitle, group.Key.ParentKey, tasks), tasks);
        }
        return chosen.Count;
    }
}
