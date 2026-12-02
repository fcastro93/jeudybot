using System.Diagnostics;
using System.Text;
using Acta.Core;
using Acta.Core.Cli;

// Comando local de Acta. La lógica está en Acta.Core (LocalCommand) para poder probarla.
Console.OutputEncoding = new UTF8Encoding(false);
using var services = new ActaServices();
return LocalCommand.Run(args, Console.Out, services, openApp: OpenApp);

static bool OpenApp()
{
    var exe = Path.Combine(AppContext.BaseDirectory, "Acta.exe");
    if (!File.Exists(exe)) return false;
    Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory });
    return true;
}
