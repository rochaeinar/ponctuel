# Ponctuel Agent

Check-in / check-out automático para `ponctuel.jalasoft.com`, según el plan `C:\Extu\Plans\plan-ponctuel-auto-checkin.md`.

> **Guía de uso paso a paso (sin tecnicismos): [`GUIA.md`](GUIA.md).**

Un agente residente detecta la actividad real (teclado/mouse más testigos: micrófono/cámara, Teams, pantalla completa, Claude Code, builds). Marca en el momento (Ponctuel no permite a usuarios normales registrar una hora pasada), avisa con notificaciones nativas y deja un registro propio para auditar contra el servidor. La contraseña nunca se guarda: cuando la sesión no se puede recuperar en silencio, pide iniciar sesión en una ventana con el portal real.

## Componentes

| Ejecutable | Rol |
|---|---|
| `ponctuel-agent.exe` | Residente en la sesión: testigos, máquina de estados, marcado, toasts, bandeja, ventana de login (WebView2) |
| `ponctuel.exe` | CLI: `in`, `out`, `status`, `today`, `week`, `audit`, `fix`, `export`, `sync`, `doctor`, `login`, `auth`, `mode`, `pause`/`resume`, `log` |
| `ponctuel-watchdog.exe` | Task Scheduler cada 5 min: verifica el latido, levanta el agente y avisa si no puede |
| `ponctuel-fake.exe` | Servidor falso local (API de Ponctuel + token endpoint de Keycloak) con inyección de fallos. **Todas las pruebas van acá, nunca a producción** |

Código: `src/Ponctuel.Core` contiene toda la lógica (motor de decisiones, cola write-ahead, autenticación, API, testigos, reportes). Agente, CLI y watchdog son capas finas encima.

## Instalar

```powershell
powershell -ExecutionPolicy Bypass -File scripts\install.ps1
```

El script:
1. Compila, corre las pruebas y publica el build autocontenido.
2. Copia los binarios a `%LOCALAPPDATA%\Ponctuel\bin`.
3. Registra las notificaciones y el esquema `ponctuel://` en HKCU.
4. Crea las tareas `\Ponctuel\Agent` (al iniciar sesión) y `\Ponctuel\Watchdog` (cada 5 min).
5. Agrega `ponctuel` al PATH y arranca el agente.

No requiere permisos de administrador. Para desinstalar: `scripts\uninstall.ps1 [-RemoveData]`.

### Instalador .exe

```powershell
powershell -ExecutionPolicy Bypass -File scripts\package.ps1 [-SkipTests] [-NoBuild]
```

Genera `OneDrive - Jalasoft\Installers\Ponctuel\PonctuelSetup.exe` (otra carpeta con `-Destination`) (~63 MB, `src/Ponctuel.Setup`): un solo archivo que trae la app comprimida y hace los pasos 2–5 de arriba, más un acceso directo en el menú Inicio y la entrada en *Aplicaciones instaladas* (que desinstala con `uninstall.ps1`). Es por usuario, no pide administrador y en una actualización conserva los datos. `--quiet` lo corre sin esperar una tecla al final.

**El agente arranca en modo sombra** (`DryRun=true`): decide, notifica y registra en `shadow.jsonl`, pero no envía nada.

## Activación (plan §11.1)

1. **Login:** cuando aparezca el aviso 🔑 (o con `ponctuel login`), iniciá sesión con *Your @jalasoft.com account*. La selección de cuenta se salta sola (`kc_idp_hint=jala-azure`).
2. **Diagnóstico:** `ponctuel doctor` debe salir todo en ✓.
3. **Prueba crítica (1 día, 2 eventos reales):** marcá tu entrada con `ponctuel in` y tu salida con `ponctuel out`. Después compará con el portal. Si algo falla, marcá en el portal como siempre.
4. **Semana en sombra:** cada día compará `ponctuel today --shadow` con tu jornada real y ajustá los techos en `config.json` si hace falta.
5. **Activar:** `ponctuel mode real` (pide escribir ACTIVAR). El primer día vigilalo y cerralo con `ponctuel audit`.

## Uso diario

```text
ponctuel status            estado del servidor, sesión, agente, cola
ponctuel today | week      resúmenes (agregá --shadow para ver lo que el agente habría hecho)
ponctuel pause 90          no automatizar por 90 min ("Sigo aquí" también funciona desde el toast)
ponctuel audit [fecha]     local vs servidor; ponctuel fix <fecha> --push-queue | --in HH:mm | --out HH:mm
ponctuel export --week 41 --format csv|md|html
```

Bandeja: verde = dentro, gris = fuera, rojo = hace falta iniciar sesión o hay una pausa anti-bloqueo; el modo sombra se ve en el texto al pasar el mouse. Clic izquierdo abre el resumen de hoy (o el login si está en rojo).

## Datos (`%LOCALAPPDATA%\Ponctuel`)

| Archivo | Contenido |
|---|---|
| `config.json` | Parámetros (plan §4.2). Lunes a viernes 07:00–23:00, 8 h/40 h, pausa tolerada de 30 min (inactividad, bloqueo o suspensión), `Holidays` |
| `token.dat` | Refresh token cifrado con DPAPI. La contraseña nunca se guarda |
| `queue.jsonl` | Cola write-ahead: cada evento se escribe aquí antes de enviarse |
| `events.jsonl` / `shadow.jsonl` | Registro propio de eventos confirmados / decisiones en modo sombra |
| `witness.jsonl` | Votos de los testigos minuto a minuto (auditar decisiones, "presencia remota") |
| `state.json`, `auth-state.json`, `heartbeat.json`, `gaps.jsonl`, `watchdog.json` | Estado durable (`.bak` incluidos) |
| `webview\` | Perfil de WebView2 (cookies de Keycloak/Entra para el re-login silencioso) |
| `logs\ponctuel-AAAA-MM-DD.log` | Log forense con el porqué de cada decisión (90 días) |

## Desarrollo

Toda la compilación (`bin`, `obj`, `publish`) va a `%LOCALAPPDATA%\PonctuelBuild`, fuera de OneDrive (`ArtifactsPath` en `Directory.Build.props`). En la carpeta del proyecto solo queda el código.

```powershell
dotnet test tests\Ponctuel.Tests                 # pruebas unitarias e integración contra el fake en memoria
dotnet run --project src\Ponctuel.Fake          # fake en http://localhost:5179
$env:PONCTUEL_HOME = "$env:TEMP\ponctuel-dev"    # datos separados de los reales
ponctuel dev use-fake                            # apunta la config al fake y siembra una sesión
Invoke-RestMethod -Method Post http://localhost:5179/_fault -ContentType application/json -Body '{"mode":"5xx","count":5}'
```

Modos de falla del fake: `5xx`, `timeout`, `401`, `429`, `drop` (acepta pero no guarda), `forbidManual`, `html403`. `POST /_revoke` invalida las sesiones. `GET /` simula el portal guardando la sesión en `sessionStorage`, así se ejercita la captura del token por WebView2.

## Contratos verificados (bundle del portal, sin escribir nada)

- `GET /api/v1/users/me` → `{ data: { _id } }` · `GET /api/v1/events/{userId}/lastEvent` → `{ data: evento }`
- `POST /api/v1/events` `{ type, location, timezoneOffset, sourceApp }`. El portal manda `location: null` cuando falla el GPS.
- `POST /api/v1/events/manual` `{ type, location: null, dateTime, timezoneOffset, sourceApp: "manual", userId }` → **401 "Only administrators can create manual events"** para usuarios normales (04/11/2026). No se usa.
- `sourceApp` ∈ `web | mobile | msteams | system | manual`. La UI muestra el origen de cada evento.
- Cloudflare desafía al User-Agent por defecto de `curl`; `Ponctuel-Agent/x.y` (identificación honesta) pasa.
