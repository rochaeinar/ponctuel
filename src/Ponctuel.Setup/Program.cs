using System.Diagnostics;
using System.IO.Compression;
using System.Security;
using System.Text;
using Microsoft.Win32;

// Ponctuel installer, per user and without admin rights (same steps as scripts\install.ps1):
//   binaries → %LOCALAPPDATA%\Ponctuel\bin, toasts + ponctuel://, Task Scheduler (agent at logon, watchdog every 5 min),
//   PATH, Start menu shortcut and an entry in "Aplicaciones instaladas" (uninstall). Data (config, logs, session) is kept.
//   PonctuelSetup.exe [--quiet]

var quiet = args.Contains("--quiet");
var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ponctuel");
var bin = Path.Combine(data, "bin");
var agent = Path.Combine(bin, "ponctuel-agent.exe");
var version = typeof(Setup).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
var user = $@"{Environment.UserDomainName}\{Environment.UserName}";
var shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Ponctuel.lnk");
const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Ponctuel";

Console.OutputEncoding = Encoding.UTF8;
Console.Title = "Instalar Ponctuel";
var code = 0;
try
{
    using var payload = typeof(Setup).Assembly.GetManifestResourceStream("payload.zip")
        ?? throw new InvalidOperationException("este instalador no trae la aplicación (se compiló sin payload: usa scripts\\package.ps1)");
    var upgrade = File.Exists(agent);
    Console.WriteLine($"Ponctuel {version}: {(upgrade ? "actualización" : "instalación")} para {user}, sin permisos de administrador.\n");

    Setup.Step("1/7 Deteniendo una instancia anterior...");
    Setup.Run("schtasks.exe", @"/End /TN \Ponctuel\Agent", check: false);
    Setup.Run("schtasks.exe", @"/End /TN \Ponctuel\Watchdog", check: false);
    foreach (var p in Process.GetProcessesByName("ponctuel-agent").Concat(Process.GetProcessesByName("ponctuel-watchdog")))
        try { p.Kill(); p.WaitForExit(5000); } catch { }

    Setup.Step($"2/7 Copiando la aplicación a {bin}...");
    Setup.Retry(() => { if (Directory.Exists(bin)) Directory.Delete(bin, true); }); // a file may stay locked a moment
    Directory.CreateDirectory(bin);
    ZipFile.ExtractToDirectory(payload, bin, overwriteFiles: true);

    Setup.Step("3/7 Registrando notificaciones y el esquema ponctuel://...");
    Setup.Run(agent, "--register");

    Setup.Step("4/7 Registrando tareas programadas...");
    Setup.RegisterTask("Agent", Setup.AgentTask(user, agent, bin));
    Setup.RegisterTask("Watchdog", Setup.WatchdogTask(user, Path.Combine(bin, "ponctuel-watchdog.exe"), bin));

    Setup.Step("5/7 Agregando ponctuel.exe al PATH del usuario...");
    var path = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? "";
    if (!path.Split(';').Contains(bin, StringComparer.OrdinalIgnoreCase))
        Environment.SetEnvironmentVariable("Path", path.TrimEnd(';') + ";" + bin, EnvironmentVariableTarget.User);

    Setup.Step("6/7 Acceso directo en el menú Inicio...");
    Setup.Run("powershell.exe", "-NoProfile -NonInteractive -Command \"$s = (New-Object -ComObject WScript.Shell).CreateShortcut('" + shortcut.Replace("'", "''") +
        "'); $s.TargetPath = '" + agent.Replace("'", "''") + "'; $s.Arguments = 'ponctuel://status'; $s.WorkingDirectory = '" + bin.Replace("'", "''") +
        "'; $s.Description = 'Ponctuel: resumen de hoy'; $s.Save()\"", check: false);

    Setup.Step("7/7 Registrando en Aplicaciones instaladas...");
    var uninstallScript = Path.Combine(data, "uninstall.ps1");
    using (var src = typeof(Setup).Assembly.GetManifestResourceStream("uninstall.ps1")!)
    using (var dst = File.Create(uninstallScript)) src.CopyTo(dst);
    using (var key = Registry.CurrentUser.CreateSubKey(UninstallKey))
    {
        key.SetValue("DisplayName", "Ponctuel");
        key.SetValue("DisplayVersion", version);
        key.SetValue("Publisher", "Ponctuel Agent (personal)");
        key.SetValue("DisplayIcon", agent);
        key.SetValue("InstallLocation", bin);
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
        key.SetValue("UninstallString", $"powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"{uninstallScript}\"");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)(new DirectoryInfo(bin).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) / 1024), RegistryValueKind.DWord);
    }

    Setup.Run("schtasks.exe", @"/Run /TN \Ponctuel\Agent");
    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"\nListo: Ponctuel {version} está corriendo (ícono en la bandeja).");
    Console.ResetColor();
    if (upgrade) Console.WriteLine("Se conservaron tu configuración, tu sesión y tu modo (sombra o real).");
    else
    {
        Console.WriteLine("Arranca en MODO SOMBRA: decide y avisa, pero no envía nada.");
        Console.WriteLine("  1. Inicia sesión cuando aparezca el aviso.");
        Console.WriteLine("  2. Cuando confíes en lo que haría, actívalo: ícono de la bandeja → Modo → Real.");
    }
    Console.WriteLine("Para desinstalar: Configuración de Windows → Aplicaciones instaladas → Ponctuel.");
}
catch (Exception ex)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine($"\nNo se pudo instalar: {ex.Message}");
    Console.ResetColor();
    code = 1;
}
if (!quiet)
{
    Console.WriteLine("\nPresiona una tecla para cerrar.");
    try { Console.ReadKey(true); } catch { }
}
return code;

static partial class Setup
{
    public static void Step(string text) => Console.WriteLine(text);

    public static void Run(string file, string arguments, bool check = true)
    {
        var psi = new ProcessStartInfo(file, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(60_000)) { try { p.Kill(); } catch { } throw new TimeoutException($"{Path.GetFileName(file)} no respondió"); }
        if (check && p.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(file)} {arguments} falló ({p.ExitCode}): {(error.Result + output.Result).Trim()}");
    }

    public static void Retry(Action action)
    {
        for (var i = 1; ; i++)
        {
            try { action(); return; }
            catch (Exception ex) when (i < 10 && ex is IOException or UnauthorizedAccessException) { Thread.Sleep(500); }
        }
    }

    public static void RegisterTask(string name, string xml)
    {
        var file = Path.Combine(Path.GetTempPath(), $"ponctuel-{name}-{Guid.NewGuid():N}.xml");
        File.WriteAllText(file, xml, Encoding.Unicode); // schtasks wants UTF-16
        try { Run("schtasks.exe", $"/Create /TN \"\\Ponctuel\\{name}\" /XML \"{file}\" /F"); }
        finally { File.Delete(file); }
    }

    static string X(string s) => SecurityElement.Escape(s);

    const string Header = """<?xml version="1.0" encoding="UTF-16"?><Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">""";

    static string Principal(string user) =>
        $"<Principals><Principal id=\"Author\"><UserId>{X(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>";

    static string Action(string exe, string dir) =>
        $"<Actions Context=\"Author\"><Exec><Command>{X(exe)}</Command><WorkingDirectory>{X(dir)}</WorkingDirectory></Exec></Actions>";

    const string Power = "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
                         "<StartWhenAvailable>true</StartWhenAvailable><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>" +
                         "<IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>";

    /// <summary>At logon, never stops, restarted every minute if it dies.</summary>
    public static string AgentTask(string user, string exe, string dir) => Header +
        "<RegistrationInfo><Description>Ponctuel: agente de check-in/check-out (residente en la sesión).</Description></RegistrationInfo>" +
        $"<Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{X(user)}</UserId></LogonTrigger></Triggers>" + Principal(user) +
        $"<Settings>{Power}<ExecutionTimeLimit>PT0S</ExecutionTimeLimit><RestartOnFailure><Interval>PT1M</Interval><Count>999</Count></RestartOnFailure></Settings>" +
        Action(exe, dir) + "</Task>";

    /// <summary>Every 5 min (and 2 min after logon): checks the agent's heartbeat and starts it if needed.</summary>
    public static string WatchdogTask(string user, string exe, string dir) => Header +
        "<RegistrationInfo><Description>Ponctuel: verifica el latido del agente cada 5 minutos y lo levanta si hace falta.</Description></RegistrationInfo>" +
        $"<Triggers><TimeTrigger><Enabled>true</Enabled><StartBoundary>{DateTime.Now.AddMinutes(1):yyyy-MM-ddTHH:mm:ss}</StartBoundary><Repetition><Interval>PT5M</Interval></Repetition></TimeTrigger>" +
        $"<LogonTrigger><Enabled>true</Enabled><UserId>{X(user)}</UserId><Delay>PT2M</Delay></LogonTrigger></Triggers>" + Principal(user) +
        $"<Settings>{Power}<ExecutionTimeLimit>PT3M</ExecutionTimeLimit></Settings>" + Action(exe, dir) + "</Task>";
}
