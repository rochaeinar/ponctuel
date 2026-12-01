# Guía de uso de Ponctuel Agent

Esta guía explica, paso a paso y sin tecnicismos, cómo pasar de marcar en el portal a que el programa marque por ti. Para los detalles técnicos está el `README.md`.

Casi todo se hace desde el **ícono de la bandeja**: el grano de café junto al reloj. Si no lo ves, está en la flechita `^` de la barra de tareas. Clic derecho abre el menú; clic izquierdo abre el resumen de hoy.

| Color del ícono (según tus marcas reales en el servidor) | Significa |
|---|---|
| 🟢 Verde | Estás dentro (con entrada marcada) |
| ⚪ Gris | Estás fuera |
| 🔴 Rojo | Hace falta iniciar sesión, o hay una pausa de seguridad |

Al pasar el mouse por encima aparece un resumen. Se calcula con tus marcas reales del servidor y se actualiza cada 5 minutos y después de cada marca:

```
Dentro desde 15:09
Hoy 5h57 de 8h · faltan 2h03 (~18:54)
Semana 14h52 de 40h
Modo sombra
```

Si hay un problema, la primera línea lo muestra en su lugar: `🔑 Falta iniciar sesión`, `⏳ 2 marca(s) en cola` o `⏸ Pausa hasta 14:30`.

---

## Paso 1: Instalar (una sola vez)

Haz doble clic en **PonctuelSetup.exe** (no pide permisos de administrador). Si no lo tienes, genéralo desde la carpeta del proyecto con `powershell -ExecutionPolicy Bypass -File scripts\package.ps1`. Queda en `OneDrive - Jalasoft\Installers\Ponctuel`.

También se puede instalar directamente desde el código con `powershell -ExecutionPolicy Bypass -File scripts\install.ps1`.

Eso copia el programa a tu equipo y hace que arranque solo cada vez que inicias sesión en Windows. Aparece el ícono en la bandeja.

Al principio queda en **modo sombra**: observa tu actividad y te avisa "habría marcado entrada a las 08:47", pero **no envía nada a Ponctuel**. Mientras tanto sigues marcando en el portal como siempre.

> Para actualizar a una versión nueva se corre el instalador nuevo (o el mismo comando). Para desinstalar: Configuración de Windows → Aplicaciones instaladas → Ponctuel. Tu sesión y tu historial se conservan.

## Paso 2: Iniciar sesión y revisar

- **Iniciar sesión:** si aparece el aviso **🔑 Iniciá sesión en Ponctuel**, haz clic en **Iniciar sesión**. Se abre una ventana con el portal. Normalmente entra sola, porque usa tu cuenta de Windows, y la ventana se cierra en unos segundos. Si pide algo (por ejemplo MFA), completalo como siempre.
  - Desde la interfaz: clic derecho en el ícono → **Iniciar sesión…**, o clic izquierdo si el ícono está rojo.
- **Revisar que todo esté bien:** esto solo existe en consola. En una terminal nueva escribe `ponctuel doctor`. Debe salir todo con ✓.

## Paso 3: Un día de prueba real (2 marcas)

Un día eliges marcar con el programa en vez del portal. **Estas marcas son reales**: las manuales siempre se envían, incluso en modo sombra.

| Cuándo | Desde la bandeja (clic derecho) | Equivalente en consola |
|---|---|---|
| Al llegar | **Marcar entrada ahora** | `ponctuel in` |
| Al irte | **Marcar salida ahora** | `ponctuel out` |

Marcar desde la bandeja o desde la consola es exactamente lo mismo: las dos opciones guardan la marca, la envían y confirman con el servidor que quedó registrada. Si no hay conexión, la marca queda guardada y se envía sola después, **con la hora del envío**.

Después **abre el portal** y confirma que aparecen las dos marcas.

> **No se puede marcar con una hora pasada.** Ponctuel solo deja hacerlo a los administradores (verificado el 04/11/2026: responde *"Only administrators can create manual events"*). Si te olvidaste de marcar, pide la corrección como siempre.

- Si algo sale mal, marcas en el portal como siempre y no pasa nada.

## Paso 4: Una semana observando

Durante una semana sigues marcando como siempre en el portal, y el programa sigue en modo sombra.

Cada día, clic izquierdo en el ícono (o clic derecho → **Resumen de hoy**). En modo sombra muestra lo que el programa **habría** marcado. Equivalente en consola: `ponctuel today --shadow`.

Compáralo con tu día real:
- **Coincide:** funciona bien.
- **Se equivoca:** por ejemplo, habría marcado salida en medio de una reunión, o se quedó "dentro" cuando ya te habías ido. Anota el día y la hora y lo ajustamos.

También te aparecen notificaciones del tipo *"(modo sombra) Habría marcado Check-Out — 13:24"*: son la misma información en el momento.

## Paso 5: Activarlo de verdad

Cuando la semana salió bien, en una terminal escribe:

```
ponctuel mode real
```

Pide escribir `ACTIVAR` para confirmar. Está solo en consola **a propósito**, para que no se active por un clic accidental. Desde ahí el programa marca por ti y ya no necesitas el portal.

Para volver al modo sombra: `ponctuel mode shadow`.

---

## Uso diario (ya activado)

| Quiero… | Desde la bandeja (clic derecho) | En consola |
|---|---|---|
| Ver cómo va mi día (cuánto falta, a qué hora completas, la semana) | Clic o doble clic en el ícono, o **Resumen de hoy** | `ponctuel today` |
| Ver mis horas válidas en Teams (verde y rojo cuentan; Ausente, Desconectado y sin datos no) | Tooltip del ícono (**Teams válido**), la tarjeta **Teams** de la vista Hoy (barra del día por estado, comparada con tus intervalos de Ponctuel; las reuniones salen aparte y la casilla **Sumar reuniones** decide si suman, encendida por defecto) y la tarjeta **Semana** (barra violeta por día) | `ponctuel teams [fecha] [--account N] [--con-reuniones]`; también sale en `ponctuel week` y en `ponctuel export` |
| Marcar entrada / salida ya | **Marcar entrada ahora** / **Marcar salida ahora** | `ponctuel in` / `ponctuel out` |
| Salir un rato y que vuelva a marcar entrada solo (almuerzo, trámite, cita) | **Salir por… → 15 min / 30 min / 45 min / 1 hora / 1 h 30 min / 2 horas**. Marca la salida ya y la entrada cuando se cumple el tiempo. Si vuelves antes: **Salir por… → Volver ahora**; si no vas a volver: **Cancelar el regreso programado** | — |
| Irme a una hora fija aunque siga en una reunión o con el equipo en uso | **Marcar salida en… → 15 min … 3 horas**. Marca la salida real a esa hora sin importar los testigos (Teams, micrófono, Claude, builds). Avisa 5 min antes, y después no vuelve a marcar entrada sola el resto del día (**Reanudar** lo deshace). **Cancelar la salida programada** si cambias de idea | — |
| Que no marque nada por un rato (almuerzo largo, trámite) | **Pausar automatización → 30 / 60 / 90 / 120 min** | `ponctuel pause 90` |
| Cancelar la pausa | **Reanudar** | `ponctuel resume` |
| Iniciar sesión | **Iniciar sesión…** | `ponctuel login` |
| Ver o cambiar la configuración (horario, feriados, umbrales, testigos, sesión…) | **Configuración…** | editar `config.json` |
| Ver el detalle de lo que hizo y por qué | **Abrir log de hoy** | `ponctuel log --today` |
| Resumen de la semana | — | `ponctuel week` |
| Revisar que el servidor tenga lo mismo que yo | — | `ponctuel audit` |
| Corregir un día | — | `ponctuel fix 2026-10-06` |
| Exportar la semana (CSV / Markdown / HTML) | — | `ponctuel export --format csv` |
| Diagnóstico completo | — | `ponctuel doctor` |
| Activar o volver al modo sombra | — | `ponctuel mode real` / `ponctuel mode shadow` |

### Avisos que pueden aparecer

| Aviso | Qué hacer |
|---|---|
| ⏳ *Vas a marcar salida por inactividad en 60 s* | Si sigues trabajando (por ejemplo leyendo), toca **Sigo aquí**. Si te vas, toca **Marcar ahora** o no hagas nada |
| Cambiar entre modo sombra y real | Ícono de la bandeja → **Modo** → *Sombra* o *Real* (pide confirmación), o el botón **Activar modo real** / **Pasar a modo sombra** de la vista Hoy. También `ponctuel mode real` |
| ⚠️ *Estás trabajando sin entrada marcada* | Aparece si usas el equipo y el servidor dice que estás fuera: olvidaste marcar (sobre todo en modo sombra) o marcaste salida tú mismo y seguiste trabajando 10 min. **Se queda en pantalla hasta que marques la entrada** y se repite cada 30 min; trae **Marcar entrada** y **No estoy trabajando** (lo silencia hasta que dejes el equipo 30 min). Se desactiva en Configuración → Horario |
| Marcar salida tú mismo (bandeja, terminal o web) | El agente **no vuelve a marcar entrada solo** por usar el equipo: te avisa (fila de arriba). Vuelve a lo normal cuando dejas el equipo 30 min, marcas entrada o empieza otro día. Una reunión en Teams sí marca entrada |
| 🎯 *Cumpliste las 8 horas de hoy* | Aparece cuando llegas a 8 h y **se queda en pantalla hasta que marques tu salida**; trae el botón **Marcar salida**. Se desactiva en Configuración → Horario |
| 🎙️ *Salida pospuesta* | Nada: el programa detectó una reunión, el micrófono o Teams y no te saca |
| 🔑 *Iniciá sesión en Ponctuel* | Toca **Iniciar sesión**. Tus marcas se guardan mientras tanto y no se pierden. Se repite cada 30 min hasta resolverlo |
| ⚠️ *No pude registrar tu entrada/salida* | Nada: se reintenta solo. Queda registrada con la hora en que por fin se envía |
| ⚠️ *Apagado inesperado con la entrada abierta* | Se cortó la luz o se apagó de golpe. Si no trabajaste en ese rato, pide la corrección a un administrador; `ponctuel fix <fecha>` te dice la hora exacta |
| 🛑 *Ponctuel no está corriendo* | El programa se cerró y no pudo volver a abrirse solo. Mientras tanto marca en el portal y avísame |

### Cuándo marca solo

- Solo **de lunes a viernes, de 07:00 a 23:00**. Sábados, domingos y feriados no marca nada.
- **Entrada:** cuando empiezas a usar la computadora, o cuando Teams se pone en rojo (ver abajo).
- **Salida:** tras 30 minutos sin tocar el teclado ni el mouse. Queda registrada **a la hora en que se envía** (unos 30 minutos después de que dejaste de usarla): Ponctuel no permite registrar una hora pasada. No sale si estás en una reunión (micrófono, cámara o Teams ocupado), presentando, o si Claude Code o un build siguen trabajando, siempre dentro de un límite de tiempo razonable.
- **Las pausas de menos de 30 minutos cuentan como trabajo**, sea cual sea el motivo: un café sin tocar la computadora, **bloquear la pantalla** (Win+L) o que la laptop se **suspenda** (también la suspensión moderna). Si la pausa llega a 30 minutos, marca la salida en ese momento. Con la pantalla bloqueada solo una llamada (micrófono, cámara o Teams en reunión) la sigue postergando. El tiempo se cambia en Configuración → Detección → *Inactividad para marcar salida*.
- **Apagar la computadora o cerrar la sesión de Windows** marca la salida al momento.
- **Escritorio remoto:** cerrar la conexión marca la salida solo si no te reconectas en **15 minutos** (cerrar y volver a abrir no cuenta como irte). Se cambia en Configuración → Detección → *Escritorio remoto: tiempo para marcar salida*. **Excepción:** si ya cumpliste las horas del día, cerrarlo marca la salida al instante, porque la laptop puede dormirse segundos después (Configuración → Detección → *Escritorio remoto: salida inmediata con las horas cumplidas*).
- **Reunión en Teams:** si estás fuera y Teams se pone en rojo (reunión, llamada, presentando), marca entrada aunque no uses esta computadora, porque la reunión puede ser en otra. Al terminar, si no la usaste, marca salida. Se apaga en Configuración → Detección → *Una reunión en Teams marca entrada*.
- **Desbloquear o reconectarte** marca la entrada al momento, sin esperar a que uses el mouse.
- **Suspensión larga:** como no se puede registrar una hora pasada, la salida queda con la hora en que la laptop despierta. Si la cierras al irte, marca salida antes (bandeja → **Marcar salida ahora**) o pide la corrección después.
- Si la jornada de un día quedó abierta (por ejemplo, la computadora se durmió antes de las 23:00), al día siguiente se cierra apenas despierta, con esa hora. Pide la corrección de ese día.
- A las **23:00** cierra la jornada si quedó abierta.

Si cierras el programa desde **Salir**, deja de marcar hasta el próximo inicio de sesión y te lo recuerda. Para un rato sin marcar es mejor **Pausar automatización**.

---

## Pendientes que decides tú

- **Feriados:** el programa no marca sábados ni domingos, pero no sabe qué días son feriados. ¿Cargo yo los feriados de Bolivia de 2026 y 2027, o los vas agregando tú?
- **Permiso de la empresa:** conviene preguntar a RRHH o a IT si está permitido usar algo que marque automáticamente. Es una consulta tuya, no técnica.
