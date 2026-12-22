using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Ponctuel.Core;

namespace Ponctuel.Agent;

/// <summary>
/// Every setting of config.json in a friendly window. Built by reflection so nothing is ever left out: known settings get a
/// Spanish label, help text and range; an unknown/new one still appears under "Otros" with its raw name.
/// DryRun is shown read-only on purpose: real mode is activated from the console (plan §11.1).
/// </summary>
sealed class SettingsWindow : Form
{
    sealed record Meta(string Tab, string Label, string Help, decimal Min = 0, decimal Max = 100_000, string? Unit = null,
        string[]? Choices = null, bool Time = false, bool ReadOnly = false);

    const string Schedule = "Horario";
    const string Detection = "Detección";
    const string Witness = "Testigos";
    const string TimesheetTab = "Timesheet";
    const string Session = "Sesión";
    const string Sending = "Envío y resiliencia";
    const string Connection = "Conexión (avanzado)";
    const string Other = "Otros";
    static readonly string[] TabOrder = [Schedule, Detection, Witness, TimesheetTab, Session, Sending, Connection, Other];

    static readonly Dictionary<string, Meta> Known = new()
    {
        // Horario
        ["WorkDays"] = new(Schedule, "Días laborales", "Solo estos días se marca automáticamente."),
        ["WorkStart"] = new(Schedule, "Inicio de la jornada", "Antes de esta hora no se marca entrada automática.", Time: true),
        ["WorkEnd"] = new(Schedule, "Fin de la jornada", "A esta hora se cierra la jornada si quedó abierta, y después no se marca nada.", Time: true),
        ["Holidays"] = new(Schedule, "Feriados", "Días que se tratan como fin de semana: no se marca nada."),
        ["DailyTargetHours"] = new(Schedule, "Objetivo diario", "Horas de trabajo por día (resúmenes, ícono y aviso).", 1, 24, "horas"),
        ["WeeklyTargetHours"] = new(Schedule, "Objetivo semanal", "Horas de trabajo por semana.", 1, 168, "horas"),
        ["NotifyMissingCheckIn"] = new(Schedule, "Avisar si trabajas sin entrada marcada", "Si estás usando el equipo y el servidor dice que estás fuera (olvidaste marcar, sobre todo en modo sombra, o marcaste salida y seguiste trabajando), aparece un aviso con el botón Marcar entrada que se queda hasta que la marques."),
        ["NotifyDailyTarget"] = new(Schedule, "Avisar al cumplir el objetivo diario", "Al llegar al objetivo aparece un aviso que se queda en pantalla hasta que marques tu salida."),

        // Detección
        ["IdleThresholdMinutes"] = new(Detection, "Inactividad para marcar salida", "Pausa tolerada: minutos sin teclado ni mouse (o con la pantalla bloqueada o el equipo suspendido) antes de marcar salida, con la hora en que empezó la pausa.", 1, 240, "min"),
        ["GraceWindowSeconds"] = new(Detection, "Tiempo para cancelar la salida", "Segundos que dura el aviso \"Vas a marcar salida\" antes de marcarla.", 0, 600, "s"),
        ["ActivityDebounceSeconds"] = new(Detection, "Actividad sostenida para marcar entrada", "Segundos de uso continuo para marcar entrada (evita que un golpe al mouse cuente).", 0, 300, "s"),
        ["MinDwellMinutes"] = new(Detection, "Tiempo mínimo entre marcas", "Evita entradas y salidas seguidas (anti-rebote).", 0, 120, "min"),
        ["MaxEventsPerDay"] = new(Detection, "Máximo de marcas automáticas por día", "Al llegar a este número deja de marcar y avisa.", 2, 200, "marcas"),
        ["PollIntervalSeconds"] = new(Detection, "Frecuencia de lectura de testigos", "Cada cuánto se revisan Teams, micrófono, Claude, etc.", 5, 600, "s"),
        ["RemoteDisconnectGraceSeconds"] = new(Detection, "Escritorio remoto: tiempo para marcar salida", "Al cerrar el escritorio remoto, se marca salida solo si no te reconectás en este tiempo (900 s = 15 min). Cerrar y volver a abrir la conexión no cuenta como irte.", 0, 7200, "s"),
        ["RemoteDisconnectEndsDoneDay"] = new(Detection, "Escritorio remoto: salida inmediata con las horas cumplidas", "Si ya cumpliste el objetivo del día, cerrar el escritorio remoto marca la salida al instante (la laptop puede dormirse segundos después). Antes de cumplirlo se espera el tiempo de arriba."),
        ["TeamsMeetingChecksIn"] = new(Detection, "Una reunión en Teams marca entrada", "Si estás fuera y Teams se pone en rojo (reunión, llamada, presentando), marca entrada aunque no uses este equipo: la reunión puede ser en otro. Al terminar la reunión, si no usás el equipo, marca salida."),
        ["SleepGapSeconds"] = new(Detection, "Detectar suspensión si el agente estuvo detenido más de", "Modern Standby no avisa a los programas: un salto de tiempo así se trata como suspensión; marca salida solo si la ausencia supera la inactividad para marcar salida.", 30, 3600, "s"),
        ["TickSeconds"] = new(Detection, "Frecuencia del ciclo principal", "Cada cuánto revisa el teclado/mouse y decide.", 1, 60, "s"),

        // Testigos
        ["Witnesses.MicCamCapMinutes"] = new(Witness, "Micrófono / cámara en uso: máximo", "Cuánto tiempo sin teclado puede sostenerte \"dentro\" una llamada en este equipo.", 0, 1440, "min"),
        ["Witnesses.TeamsStrongCapMinutes"] = new(Witness, "Teams en rojo (Ocupado / Reunión / No molestar): máximo", "Reunión real, aunque sea desde el celular.", 0, 1440, "min"),
        ["Witnesses.TeamsAvailableCapMinutes"] = new(Witness, "Teams en verde con el equipo quieto: máximo", "Teams tarda en ponerse en Ausente; por eso es menor (se bajó a 60 tras el almuerzo del 06/10).", 0, 1440, "min"),
        ["Witnesses.TeamsIdleCapMinutes"] = new(Witness, "Teams \"disponible pero inactivo\": máximo", "Verde ya degradado por inactividad local.", 0, 1440, "min"),
        ["Witnesses.TeamsDebounceSeconds"] = new(Witness, "Estabilidad del estado de Teams", "Un estado de Teams cuenta solo si se mantiene este tiempo (ignora parpadeos).", 0, 3600, "s"),
        ["Witnesses.TeamsCloudContext"] = new(Witness, "Cuenta de Teams a leer", "Filtro del contexto de nube en el log de Teams. Con varias cuentas abiertas se usa el estado de todas: una reunión en cualquiera cuenta como presencia."),
        ["Witnesses.TeamsLogDirectory"] = new(Witness, "Carpeta de logs de Teams", "Vacío = la ubicación estándar de Teams nuevo."),
        ["Witnesses.TeamsCompanyAccount"] = new(Witness, "Cuenta de Teams para las horas válidas", "1 = primera cuenta activa, 2 = segunda (como en \"Cuentas ahora\" de la vista Hoy). 0 = todas combinadas.", 0, 9),
        ["Witnesses.TeamsCountMeetings"] = new(Witness, "Sumar reuniones (rojo) a las horas válidas de Teams", "Encendido (lo normal): la herramienta de la empresa registra las reuniones. Apagado = solo verde. Las reuniones se muestran aparte igual. También se cambia desde la vista Hoy."),
        ["Witnesses.FullscreenCapMinutes"] = new(Witness, "Pantalla completa / presentación: máximo", "Video o presentación sin tocar el teclado.", 0, 1440, "min"),
        ["Witnesses.ClaudeCapMinutes"] = new(Witness, "Claude Code trabajando: máximo", "Mientras Claude escribe, cuenta como trabajo hasta este límite.", 0, 1440, "min"),
        ["Witnesses.ClaudeActiveMinutes"] = new(Witness, "Claude cuenta como activo si escribió hace menos de", "Antigüedad máxima del último cambio en sus transcripts.", 1, 60, "min"),
        ["Witnesses.ClaudeProjectsDirectory"] = new(Witness, "Carpeta de proyectos de Claude", "Vacío = %USERPROFILE%\\.claude\\projects."),
        ["Witnesses.ProcessScanSeconds"] = new(Witness, "Frecuencia de búsqueda de procesos", "Cada cuánto se buscan builds/tests corriendo.", 10, 3600, "s"),
        ["Witnesses.Processes"] = new(Witness, "Procesos que cuentan como trabajo", "Regla = nombre + patrón (regex sobre la línea de comando) + máximo en minutos. Fuerza: Weak, Medium o Strong."),

        // Timesheet
        ["Timesheet.Enabled"] = new(TimesheetTab, "Usar el timesheet", "Encendido: pestaña Timesheet en la vista Hoy, borrador con /daily-status al cumplir el objetivo y aviso para llenarlo al terminar la jornada. Apagado: no hay borradores ni avisos de timesheet. También se cambia desde la vista Hoy."),
        ["Timesheet.MinimumMinutes"] = new(TimesheetTab, "Mínimo por día", "El borrador nunca suma menos que esto (ni menos que lo trabajado en Ponctuel).", 15, 1440, "min"),
        ["Timesheet.RoundToMinutes"] = new(TimesheetTab, "Redondear lo trabajado a", "Lo trabajado se redondea hacia arriba a este múltiplo para el total del borrador.", 1, 60, "min"),
        ["Timesheet.Projects"] = new(TimesheetTab, "Proyectos", "Lista de proyectos (id y nombre, como en el portal). Los que ya usaste en registros guardados también aparecen."),
        ["Timesheet.DefaultProjectId"] = new(TimesheetTab, "Proyecto por defecto (id)", "Se usa en registros nuevos y cuando /daily-status nombra un proyecto desconocido."),
        ["Timesheet.Categories"] = new(TimesheetTab, "Categorías", "Valores que acepta el portal (por ejemplo development, training, meeting)."),
        ["Timesheet.DefaultCategory"] = new(TimesheetTab, "Categoría por defecto", "Para registros nuevos."),
        ["Timesheet.SuggestCommand"] = new(TimesheetTab, "Comando para prellenar", "Claude Code (claude) en modo sin ventana."),
        ["Timesheet.SuggestArguments"] = new(TimesheetTab, "Argumentos del comando", "{date} = el día, {categories} = las categorías del dropdown, {claudeProjects} = la carpeta de tus chats de Claude Code. Solo herramientas de lectura: no hay nadie para aprobar permisos."),
        ["Timesheet.SuggestTimeoutSeconds"] = new(TimesheetTab, "Tiempo máximo para prellenar", "Pasado este tiempo se usa un borrador simple con las horas del día.", 30, 1800, "s"),
        ["Timesheet.SuggestWorkingDirectory"] = new(TimesheetTab, "Carpeta de tus repositorios", "Donde corre /daily-status: un repositorio git o la carpeta que contiene tus repositorios. Vacío = tu carpeta de usuario."),
        ["Timesheet.ListPath"] = new(Connection, "Timesheet: ruta para leer", "GET con tus registros (visto en el portal). Marcadores opcionales: {userId}, {from}, {to}."),
        ["Timesheet.ProjectsPath"] = new(Connection, "Timesheet: ruta de proyectos", "GET con la lista del dropdown de proyectos (visto en el portal). Marcador: {userId}."),
        ["Timesheet.CreatePath"] = new(Connection, "Timesheet: ruta para crear", "POST con el registro."),
        ["Timesheet.ItemPath"] = new(Connection, "Timesheet: ruta de un registro", "PUT para editar y DELETE para eliminar. Marcador: {id}."),

        // Sesión
        ["RefreshAtLifetimePct"] = new(Session, "Renovar la sesión al", "Porcentaje de vida del token al que se renueva, antes de que venza.", 10, 95, "%"),
        ["CanaryCheckTime"] = new(Session, "Chequeo matinal de la sesión", "En días laborales, a esta hora se valida la sesión antes de empezar.", Time: true),
        ["SilentReauthDelayMinutes"] = new(Session, "Reintentos de re-login silencioso", "Minutos de espera antes de cada intento, separados por coma (ej. 1, 5, 15)."),
        ["LoginReminderMinutes"] = new(Session, "Repetir el aviso \"Iniciá sesión\" cada", "Se repite hasta que inicies sesión, también fuera del horario.", 5, 1440, "min"),
        ["LoginWindowTimeoutMinutes"] = new(Session, "La ventana de login se cierra sola tras", "Si no terminás de iniciar sesión.", 1, 120, "min"),
        ["SilentLoginTimeoutSeconds"] = new(Session, "Tiempo máximo del login silencioso", "", 10, 600, "s"),
        ["RateLimitPauseMinutes"] = new(Session, "Pausa anti-bloqueo de cuenta", "Si Keycloak pide frenar (429), no se intenta nada durante este tiempo.", 5, 1440, "min"),
        ["HttpTimeoutSeconds"] = new(Session, "Tiempo máximo por llamada al servidor", "", 2, 300, "s"),

        // Envío y resiliencia
        ["DryRun"] = new(Sending, "Modo", "Se cambia solo desde la consola, a propósito: ponctuel mode real | ponctuel mode shadow.", ReadOnly: true),
        ["SourceApp"] = new(Sending, "Origen de las marcas automáticas", "Valor de sourceApp que ve Ponctuel. El portal web usa \"web\".", Choices: ["web", "mobile", "msteams", "system", "manual"]),
        ["FixedLocation"] = new(Sending, "Ubicación fija", "Sin marcar se envía location: null (lo mismo que hace el portal cuando no hay GPS)."),
        ["UnexpectedGapMinutes"] = new(Sending, "Avisar apagado inesperado si duró más de", "Corte de luz o apagado forzado con la entrada abierta.", 1, 1440, "min"),
        ["WatchdogAlertAfterFailures"] = new(Sending, "Avisar si el watchdog falla", "Intentos fallidos seguidos de levantar el agente antes de avisar (cada intento = 5 min).", 1, 50, "intentos"),
        ["HeartbeatStaleMinutes"] = new(Sending, "Considerar colgado el agente tras", "Minutos sin latido para que el watchdog lo reinicie.", 1, 60, "min"),

        // Conexión
        ["ApiBaseUrl"] = new(Connection, "API de Ponctuel", "Cambiar solo para pruebas (servidor falso)."),
        ["PortalUrl"] = new(Connection, "Portal (ventana de login)", ""),
        ["Authority"] = new(Connection, "Keycloak (realm)", ""),
        ["ClientId"] = new(Connection, "Client ID OIDC", ""),
        ["OidcStorageKey"] = new(Connection, "Clave de la sesión en el portal", "Dónde guarda el portal la sesión (sessionStorage)."),
        ["IdpHint"] = new(Connection, "Proveedor de login preseleccionado", "jala-azure = \"Your @jalasoft.com account\". Vacío = mostrar la pantalla de elección."),
        ["IdpButtonText"] = new(Connection, "Texto del botón de respaldo", "Si la preselección falla, se hace clic en el botón que contiene este texto."),
    };

    readonly PonctuelServices _s;
    readonly Action _onSaved;
    readonly List<(string Key, PropertyInfo Prop, Func<object?> Read)> _bindings = [];
    readonly ToolTip _tips = new();

    public SettingsWindow(PonctuelServices services, Action onSaved)
    {
        _s = services;
        _onSaved = onSaved;
        Text = "Ponctuel — Configuración";
        Icon = Icons.For(Icons.In, false);
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(780, 720);
        MinimumSize = new Size(640, 480);
        Font = new Font("Segoe UI", 9.5f);

        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(12, 6) };
        var pages = TabOrder.ToDictionary(t => t, t => NewPage(t));
        AddProperties(_s.Config, "", pages);
        foreach (var name in TabOrder)
            if (pages[name].Panel.Controls.Count > 0) tabs.TabPages.Add(pages[name].Page);

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 52, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        var save = new Button { Text = "Guardar", Width = 110, Height = 32 };
        var cancel = new Button { Text = "Cancelar", Width = 100, Height = 32, DialogResult = DialogResult.Cancel };
        var defaults = new Button { Text = "Valores por defecto…", Width = 160, Height = 32 };
        var openFile = new Button { Text = "Abrir config.json", Width = 140, Height = 32 };
        var openDir = new Button { Text = "Carpeta de datos", Width = 140, Height = 32 };
        save.Click += (_, _) => Save();
        cancel.Click += (_, _) => Close();
        defaults.Click += (_, _) => RestoreDefaults();
        openFile.Click += (_, _) => Process.Start(new ProcessStartInfo("notepad.exe", $"\"{_s.Paths.Config}\"") { UseShellExecute = false });
        openDir.Click += (_, _) => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_s.Paths.Root}\"") { UseShellExecute = false });
        bottom.Controls.AddRange([save, cancel, defaults, openFile, openDir]);
        AcceptButton = save;
        CancelButton = cancel;

        Controls.Add(tabs);
        Controls.Add(bottom);
    }

    static (TabPage Page, FlowLayoutPanel Panel) NewPage(string title)
    {
        var panel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(12, 10, 24, 10),
        };
        var page = new TabPage(title);
        page.Controls.Add(panel);
        return (page, panel);
    }

    void AddProperties(object target, string prefix, Dictionary<string, (TabPage Page, FlowLayoutPanel Panel)> pages)
    {
        foreach (var prop in target.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.CanWrite))
        {
            var key = prefix + prop.Name;
            var value = prop.GetValue(target);
            if (prop.PropertyType == typeof(WitnessSettings))
            {
                AddProperties(value ?? new WitnessSettings(), key + ".", pages);
                continue;
            }
            if (prop.PropertyType == typeof(TimesheetSettings))
            {
                AddProperties(value ?? new TimesheetSettings(), key + ".", pages);
                continue;
            }
            var meta = Known.GetValueOrDefault(key) ?? new Meta(Other, key, "Parámetro sin descripción todavía.");
            var panel = pages[meta.Tab].Panel;
            var nullable = new NullabilityInfoContext().Create(prop).WriteState == NullabilityState.Nullable;
            var (editor, read) = BuildEditor(prop.PropertyType, value, meta, nullable);
            AddRow(panel, meta, editor);
            if (!meta.ReadOnly) _bindings.Add((key, prop, read));
        }
    }

    void AddRow(FlowLayoutPanel panel, Meta meta, Control editor)
    {
        var width = 660;
        if (editor is not CheckBox)
            panel.Controls.Add(new Label { Text = meta.Label, AutoSize = false, Width = width, Height = 22, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 8, 0, 0) });
        editor.Margin = new Padding(editor is CheckBox ? 0 : 2, editor is CheckBox ? 10 : 2, 0, 0);
        panel.Controls.Add(editor);
        if (!string.IsNullOrWhiteSpace(meta.Help))
            panel.Controls.Add(new Label { Text = meta.Help, AutoSize = false, Width = width, Height = 34, ForeColor = SystemColors.GrayText, Margin = new Padding(2, 2, 0, 4) });
    }

    (Control Editor, Func<object?> Read) BuildEditor(Type type, object? value, Meta meta, bool nullable)
    {
        if (meta.ReadOnly && type == typeof(bool))
        {
            var text = (bool)value! ? "SOMBRA — decide y avisa, pero no envía nada" : "REAL — marca de verdad";
            return (new Label { Text = text, AutoSize = true, Font = new Font(Font, FontStyle.Bold) }, () => value);
        }
        if (type == typeof(bool))
        {
            var box = new CheckBox { Text = meta.Label, Checked = (bool)value!, AutoSize = true, Font = new Font(Font, FontStyle.Bold) };
            return (box, () => box.Checked);
        }
        if (type == typeof(int) || type == typeof(double))
        {
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            var num = new NumericUpDown
            {
                Minimum = meta.Min, Maximum = meta.Max, DecimalPlaces = type == typeof(double) ? 1 : 0,
                Increment = type == typeof(double) ? 0.5m : 1, Width = 100,
            };
            num.Value = Math.Clamp(Convert.ToDecimal(value), meta.Min, meta.Max);
            row.Controls.Add(num);
            if (meta.Unit is not null) row.Controls.Add(new Label { Text = meta.Unit, AutoSize = true, Margin = new Padding(6, 6, 0, 0) });
            return (row, () => type == typeof(int) ? (int)num.Value : (double)num.Value);
        }
        if (type == typeof(string) && meta.Choices is not null)
        {
            var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
            combo.Items.AddRange(meta.Choices.Cast<object>().ToArray());
            combo.SelectedItem = meta.Choices.Contains(value as string) ? value : meta.Choices[0];
            return (combo, () => combo.SelectedItem as string);
        }
        if (type == typeof(string) && meta.Time)
        {
            var picker = new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm", ShowUpDown = true, Width = 90 };
            picker.Value = DateTime.Today + (TimeSpan.TryParse(value as string, out var t) ? t : TimeSpan.Zero);
            return (picker, () => picker.Value.ToString("HH:mm"));
        }
        if (type == typeof(string))
        {
            var box = new TextBox { Text = value as string ?? "", Width = 640 };
            return (box, () => box.Text.Trim() is { Length: > 0 } s ? s : nullable ? null : "");
        }
        if (type == typeof(List<int>))
        {
            var box = new TextBox { Text = string.Join(", ", (List<int>)value!), Width = 200 };
            return (box, () => box.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => int.TryParse(x, out var n) ? n : throw new FormatException($"\"{x}\" no es un número ({meta.Label})")).ToList());
        }
        if (type == typeof(List<DayOfWeek>)) return DaysEditor((List<DayOfWeek>)value!);
        if (type == typeof(List<DateOnly>)) return HolidaysEditor((List<DateOnly>)value!);
        if (type == typeof(GeoPoint)) return LocationEditor(value as GeoPoint);
        if (type == typeof(List<ProcessWitnessRule>)) return ProcessesEditor((List<ProcessWitnessRule>)value!);

        // Unknown type: shown as JSON, editable as JSON.
        var json = new TextBox { Text = JsonSerializer.Serialize(value, type, Json.Config), Multiline = true, Width = 640, Height = 80, ScrollBars = ScrollBars.Vertical };
        return (json, () => JsonSerializer.Deserialize(json.Text, type, Json.Config));
    }

    static (Control, Func<object?>) DaysEditor(List<DayOfWeek> days)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        var order = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday };
        var boxes = order.Select(d => new CheckBox { Text = Spanish.Short(d), Checked = days.Contains(d), AutoSize = true, Tag = d }).ToList();
        row.Controls.AddRange(boxes.Cast<Control>().ToArray());
        return (row, () => boxes.Where(b => b.Checked).Select(b => (DayOfWeek)b.Tag!).ToList());
    }

    static (Control, Func<object?>) HolidaysEditor(List<DateOnly> holidays)
    {
        var panel = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        var list = new ListBox { Width = 260, Height = 110 };
        foreach (var d in holidays.Order()) list.Items.Add(d);
        list.Format += (_, e) => { if (e.ListItem is DateOnly d) e.Value = $"{d:yyyy-MM-dd} · {Spanish.DayName(d.DayOfWeek)}"; };
        list.FormattingEnabled = true;
        var side = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        var picker = new DateTimePicker { Format = DateTimePickerFormat.Short, Width = 130 };
        var add = new Button { Text = "Agregar", Width = 130, Height = 30 };
        var remove = new Button { Text = "Quitar seleccionado", Width = 130, Height = 30 };
        add.Click += (_, _) =>
        {
            var d = DateOnly.FromDateTime(picker.Value);
            if (list.Items.Cast<DateOnly>().Contains(d)) return;
            var all = list.Items.Cast<DateOnly>().Append(d).Order().ToList();
            list.Items.Clear();
            foreach (var x in all) list.Items.Add(x);
        };
        remove.Click += (_, _) => { if (list.SelectedItem is not null) list.Items.Remove(list.SelectedItem); };
        side.Controls.AddRange([picker, add, remove]);
        panel.Controls.AddRange([list, side]);
        return (panel, () => list.Items.Cast<DateOnly>().ToList());
    }

    static (Control, Func<object?>) LocationEditor(GeoPoint? point)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        var use = new CheckBox { Text = "Usar", Checked = point is not null, AutoSize = true, Margin = new Padding(0, 4, 12, 0) };
        NumericUpDown Coord(decimal value, decimal limit) => new()
        {
            DecimalPlaces = 6, Minimum = -limit, Maximum = limit, Increment = 0.0001m, Width = 120, Value = value, Enabled = point is not null,
        };
        var lat = Coord((decimal)(point?.Latitude ?? 0), 90);
        var lon = Coord((decimal)(point?.Longitude ?? 0), 180);
        use.CheckedChanged += (_, _) => lat.Enabled = lon.Enabled = use.Checked;
        row.Controls.AddRange([use, new Label { Text = "Latitud", AutoSize = true, Margin = new Padding(0, 6, 4, 0) }, lat,
            new Label { Text = "Longitud", AutoSize = true, Margin = new Padding(12, 6, 4, 0) }, lon]);
        return (row, () => use.Checked ? new GeoPoint((double)lat.Value, (double)lon.Value) : null);
    }

    sealed class RuleRow
    {
        public string Nombre { get; set; } = "";
        public string Patrón { get; set; } = "";
        public int Máximo_min { get; set; } = 45;
        public string Fuerza { get; set; } = "Weak";
    }

    static (Control, Func<object?>) ProcessesEditor(List<ProcessWitnessRule> rules)
    {
        var rows = new BindingList<RuleRow>(rules.Select(r => new RuleRow { Nombre = r.Name, Patrón = r.Pattern, Máximo_min = r.CapMinutes, Fuerza = r.Strength }).ToList());
        var grid = new DataGridView
        {
            Width = 660, Height = 150, AutoGenerateColumns = false, AllowUserToAddRows = true, AllowUserToDeleteRows = true,
            RowHeadersWidth = 24, DataSource = rows, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        };
        grid.Columns.Add(new DataGridViewTextBoxColumn { DataPropertyName = "Nombre", HeaderText = "Nombre", FillWeight = 20 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { DataPropertyName = "Patrón", HeaderText = "Patrón (regex)", FillWeight = 60 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { DataPropertyName = "Máximo_min", HeaderText = "Máx. (min)", FillWeight = 10 });
        var strength = new DataGridViewComboBoxColumn { DataPropertyName = "Fuerza", HeaderText = "Fuerza", FillWeight = 12 };
        strength.Items.AddRange("Weak", "Medium", "Strong");
        grid.Columns.Add(strength);
        return (grid, () => rows.Where(r => !string.IsNullOrWhiteSpace(r.Patrón)).Select(r =>
        {
            _ = new System.Text.RegularExpressions.Regex(r.Patrón); // validate
            return new ProcessWitnessRule { Name = r.Nombre, Pattern = r.Patrón, CapMinutes = r.Máximo_min, Strength = r.Fuerza };
        }).ToList());
    }

    void Save()
    {
        PonctuelConfig updated;
        try
        {
            updated = JsonSerializer.Deserialize<PonctuelConfig>(JsonSerializer.Serialize(_s.Config, Json.Config), Json.Config)!;
            foreach (var (key, prop, read) in _bindings)
            {
                object target = key.StartsWith("Witnesses.") ? updated.Witnesses : key.StartsWith("Timesheet.") ? updated.Timesheet : updated;
                prop.SetValue(target, read());
            }
            Validate(updated);
        }
        catch (Exception ex)
        {
            var message = ex is TargetInvocationException { InnerException: { } inner } ? inner.Message : ex.Message;
            MessageBox.Show(this, message, "Ponctuel — Revisá la configuración", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        updated.Save(_s.Paths);
        _s.Log.Write("SETTINGS", "configuración guardada desde la ventana");
        _onSaved();
        Close();
    }

    static void Validate(PonctuelConfig c)
    {
        if (c.WorkDays.Count == 0) throw new InvalidOperationException("Elegí al menos un día laboral.");
        if (TimeSpan.Parse(c.WorkStart) >= TimeSpan.Parse(c.WorkEnd)) throw new InvalidOperationException("El inicio de la jornada debe ser anterior al fin.");
        if (c.SilentReauthDelayMinutes.Count == 0) throw new InvalidOperationException("Indicá al menos un reintento de re-login silencioso.");
        foreach (var url in new[] { c.ApiBaseUrl, c.PortalUrl, c.Authority })
            if (!Uri.TryCreate(url, UriKind.Absolute, out _)) throw new InvalidOperationException($"\"{url}\" no es una dirección válida.");
    }

    void RestoreDefaults()
    {
        if (MessageBox.Show(this, "¿Volver todos los valores a los de fábrica? El modo (sombra/real) se conserva.", "Ponctuel",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        new PonctuelConfig { DryRun = _s.Config.DryRun }.Save(_s.Paths);
        _s.Log.Write("SETTINGS", "valores por defecto restaurados desde la ventana");
        _onSaved();
        Close();
    }
}
