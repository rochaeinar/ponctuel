using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Ponctuel.Core;

namespace Ponctuel.Agent;

/// <summary>
/// Icons from the Ponctuel logo (Assets/ponctuel.png: white bean on green). The background is recoloured by state:
/// original green = inside, gray = outside, red = needs login / breaker.
/// </summary>
static class Icons
{
    public static readonly Color In = Color.FromArgb(0x21, 0xE6, 0x8A);
    public static readonly Color Out = Color.FromArgb(0x7A, 0x80, 0x88);
    public static readonly Color Alert = Color.FromArgb(0xD2, 0x3B, 0x3B);

    static readonly Dictionary<(Color, bool), Icon> Cache = [];
    static readonly Lazy<Bitmap> Logo = new(() =>
    {
        using var stream = typeof(Icons).Assembly.GetManifestResourceStream("Ponctuel.Agent.Assets.ponctuel.png")!;
        return new Bitmap(stream);
    });

    public static Icon For(Color color, bool shadow)
    {
        if (Cache.TryGetValue((color, shadow), out var icon)) return icon;
        using var bmp = Draw(32, color, shadow);
        icon = Icon.FromHandle(bmp.GetHicon());
        Cache[(color, shadow)] = icon;
        return icon;
    }

    public static Bitmap Draw(int size, Color color, bool shadow)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(Logo.Value, 0, 0, size, size);
        }
        // Shadow mode is shown in the tooltip and the menu, not on the icon.
        if (color != In) Recolor(bmp, color);
        return bmp;
    }

    /// <summary>The bean is white and the background green: the red channel tells how much "bean" each pixel is.</summary>
    static void Recolor(Bitmap bmp, Color background)
    {
        for (var y = 0; y < bmp.Height; y++)
        for (var x = 0; x < bmp.Width; x++)
        {
            var p = bmp.GetPixel(x, y);
            if (p.A == 0) continue;
            var t = Math.Clamp((p.R - In.R) / (double)(255 - In.R), 0, 1);
            int Mix(int bg) => (int)Math.Round(bg + (255 - bg) * t);
            bmp.SetPixel(x, y, Color.FromArgb(p.A, Mix(background.R), Mix(background.G), Mix(background.B)));
        }
    }

    public static void WritePng(string path)
    {
        try
        {
            using var bmp = Draw(128, In, false);
            bmp.Save(path, ImageFormat.Png);
        }
        catch { }
    }
}

/// <summary>Receives ponctuel:// messages (toast buttons, CLI, second instances). Only the current user can connect.</summary>
sealed class PipeServer : IDisposable
{
    readonly Action<string> _onMessage;
    readonly CancellationTokenSource _cts = new();

    public PipeServer(Action<string> onMessage)
    {
        _onMessage = onMessage;
        _ = Task.Run(LoopAsync);
    }

    async Task LoopAsync()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var server = NamedPipeServerStreamAcl.Create(AgentPipe.Name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 0, 0, security);
                await server.WaitForConnectionAsync(_cts.Token);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var line = await reader.ReadLineAsync(_cts.Token);
                if (!string.IsNullOrWhiteSpace(line)) _onMessage(line.Trim());
            }
            catch (OperationCanceledException) { break; }
            catch { await Task.Delay(500); }
        }
    }

    public void Dispose() => _cts.Cancel();
}

/// <summary>
/// Hidden top-level window: receives WM_QUERYENDSESSION before the session ends so the checkout can be
/// written and sent synchronously (plan §4.1, §9.1.1), with ShutdownBlockReasonCreate while it runs.
/// </summary>
sealed class PowerWindow : NativeWindow, IDisposable
{
    const int WM_QUERYENDSESSION = 0x0011;
    const int WM_ENDSESSION = 0x0016;
    readonly Action<string> _onShutdown;
    readonly Action _onEnded;

    public PowerWindow(Action<string> onShutdown, Action onEnded)
    {
        _onShutdown = onShutdown;
        _onEnded = onEnded;
        CreateHandle(new CreateParams { Caption = "Ponctuel.PowerWindow" });
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_QUERYENDSESSION)
        {
            const long ENDSESSION_LOGOFF = 0x80000000;
            var why = ((long)m.LParam & ENDSESSION_LOGOFF) != 0 ? "cierre de sesión" : "apagado/reinicio";
            Native.ShutdownBlockReasonCreate(Handle, "Ponctuel registrando salida…");
            try { _onShutdown(why); }
            finally { Native.ShutdownBlockReasonDestroy(Handle); }
            m.Result = 1;
            return;
        }
        if (m.Msg == WM_ENDSESSION && m.WParam != IntPtr.Zero) _onEnded();
        base.WndProc(ref m);
    }

    public void Dispose() => DestroyHandle();
}

/// <summary>Monospace text viewer for the daily summary / status.</summary>
sealed class TextWindow : Form
{
    public TextWindow(string title, string text)
    {
        Text = title;
        Icon = Icons.For(Icons.In, false);
        Size = new Size(720, 520);
        StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(new TextBox
        {
            Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Both, WordWrap = false,
            Font = new Font("Cascadia Mono", 10f, FontStyle.Regular, GraphicsUnit.Point, 0, false), Text = text.Replace("\n", "\r\n"),
            BackColor = SystemColors.Window,
        });
    }
}

/// <summary>Time picker for "Marcar con otra hora": today, not in the future.</summary>
sealed class TimeDialog : Form
{
    readonly DateTimePicker _picker;
    readonly DateTimeOffset _now;

    public DateTimeOffset Value { get; private set; }

    public TimeDialog(EventType type, DateTimeOffset now)
    {
        _now = now;
        Text = $"Ponctuel — {type.Label()} con otra hora";
        Icon = Icons.For(Icons.In, false);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(360, 150);
        Font = new Font("Segoe UI", 10f);
        var label = new Label
        {
            Text = $"¿A qué hora de hoy ({now.LocalDateTime:dd/MM}) registrar la {(type == EventType.CheckIn ? "entrada" : "salida")}?",
            Location = new Point(16, 14), Size = new Size(330, 40),
        };
        _picker = new DateTimePicker
        {
            Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm", ShowUpDown = true,
            Value = now.LocalDateTime, Location = new Point(16, 60), Width = 100,
        };
        var ok = new Button { Text = "Registrar", DialogResult = DialogResult.None, Location = new Point(168, 104), Width = 90 };
        var cancel = new Button { Text = "Cancelar", DialogResult = DialogResult.Cancel, Location = new Point(264, 104), Width = 80 };
        ok.Click += (_, _) =>
        {
            var local = now.LocalDateTime.Date + _picker.Value.TimeOfDay;
            local = local.AddSeconds(-local.Second);
            var at = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
            if (at > _now)
            {
                MessageBox.Show("La hora no puede estar en el futuro.", "Ponctuel", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Value = at;
            DialogResult = DialogResult.OK;
        };
        AcceptButton = ok;
        CancelButton = cancel;
        Controls.AddRange([label, _picker, ok, cancel]);
    }
}
