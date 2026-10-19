using Ponctuel.Core;

namespace Ponctuel.Agent;

static class Program
{
    /// <summary>
    /// Single instance per user (plan §9 item 1). A second launch — typically a toast button opening ponctuel://login —
    /// forwards its URI to the running agent through the named pipe and exits.
    /// </summary>
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--register"))
        {
            var paths = new PonctuelPaths();
            Icons.WritePng(paths.Icon);
            Registration.Register(Application.ExecutablePath, paths.Icon);
            return 0;
        }
        if (args.Length == 2 && args[0] == "--render-icons")
        {
            Directory.CreateDirectory(args[1]);
            foreach (var (name, color) in new[] { ("in", Icons.In), ("out", Icons.Out), ("alert", Icons.Alert) })
            foreach (var shadow in new[] { false, true })
            {
                using var bmp = Icons.Draw(64, color, shadow);
                bmp.Save(Path.Combine(args[1], $"{name}{(shadow ? "-shadow" : "")}.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
            return 0;
        }
        if (args.Length == 2 && args[0] == "--render-settings")
        {
            // Screenshots of every settings tab (UI check without user interaction). Reads the config, never saves.
            ApplicationConfiguration.Initialize();
            Directory.CreateDirectory(args[1]);
            using var services = new PonctuelServices("render");
            using var window = new SettingsWindow(services, () => { });
            window.StartPosition = FormStartPosition.Manual;
            window.Location = new Point(-4000, -4000);
            window.Show();
            var tabs = window.Controls.OfType<TabControl>().Single();
            for (var i = 0; i < tabs.TabPages.Count; i++)
            {
                tabs.SelectedIndex = i;
                Application.DoEvents();
                using var bmp = new Bitmap(window.Width, window.Height);
                window.DrawToBitmap(bmp, new Rectangle(Point.Empty, window.Size));
                bmp.Save(Path.Combine(args[1], $"{i}-{tabs.TabPages[i].Text.Split(' ')[0]}.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
            return 0;
        }
        if (args.Contains("--unregister"))
        {
            Registration.Unregister();
            return 0;
        }

        var uri = args.FirstOrDefault(a => a.StartsWith("ponctuel://", StringComparison.OrdinalIgnoreCase));
        using var instance = new Mutex(true, @"Local\Ponctuel.Agent.Instance." + Environment.UserName, out var first);
        if (!first)
        {
            if (uri is not null)
            {
                // The running agent may still be starting its pipe: retry briefly.
                for (var i = 0; i < 10 && !AgentPipe.TrySend(uri); i++) Thread.Sleep(500);
            }
            return 0;
        }

        // Be notified of shutdown before ordinary applications (0x3FF = highest application level).
        Native.SetProcessShutdownParameters(0x3FF, 0);
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => new ForensicLog(new PonctuelPaths(), "agent").Error("UI_EXCEPTION", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            new ForensicLog(new PonctuelPaths(), "agent").Write("FATAL", e.ExceptionObject.ToString() ?? "?");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            new ForensicLog(new PonctuelPaths(), "agent").Error("TASK_EXCEPTION", e.Exception);
            e.SetObserved();
        };
        Application.Run(new AgentContext(uri));
        return 0;
    }
}
