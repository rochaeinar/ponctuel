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

Abre PowerShell en la carpeta del proyecto y pega:

```
powershell -ExecutionPolicy Bypass -File scripts\install.ps1
```

Eso copia el programa a tu equipo y hace que arranque solo cada vez que inicias sesión en Windows. Aparece el ícono en la bandeja.

Al principio queda en **modo sombra**: observa tu actividad y te avisa "habría marcado entrada a las 08:47", pero **no envía nada a Ponctuel**. Mientras tanto sigues marcando en el portal como siempre.

> Para actualizar a una versión nueva se corre el mismo comando. Tu sesión y tu historial se conservan.

## Paso 2: Iniciar sesión y revisar

- **Iniciar sesión:** si aparece el aviso **🔑 Iniciá sesión en Ponctuel**, haz clic en **Iniciar sesión**. Se abre una ventana con el portal. Normalmente entra sola, porque usa tu cuenta de Windows, y la ventana se cierra en unos segundos. Si pide algo (por ejemplo MFA), completalo como siempre.
  - Desde la interfaz: clic derecho en el ícono → **Iniciar sesión…**, o clic izquierdo si el ícono está rojo.
- **Revisar que todo esté bien:** esto solo existe en consola. En una terminal nueva escribe `ponctuel doctor`. Debe salir todo con ✓.

## Paso 3: Un día de prueba real (2 marcas)

Un día eliges marcar con el programa en vez del portal. **Estas marcas son reales**: las manuales siempre se envían, incluso en modo sombra.

| Cuándo | Desde la bandeja (clic derecho) | Equivalente en consola |
|---|---|---|
| Al llegar | **Marcar entrada ahora** | `ponctuel in` |
| Al irte | **Marcar con otra hora → Salida a las…** y eliges la hora real a la que te fuiste | `ponctuel out --at 18:00` |

Marcar desde la bandeja o desde la consola es exactamente lo mismo: las dos opciones guardan la marca, la envían y confirman con el servidor que quedó registrada. Si no hay conexión, la marca queda guardada con su hora y se envía sola después.

Después **abre el portal** y confirma que aparecen las dos marcas con la hora correcta.

- Si la salida aparece con la hora que elegiste: ✅ Ponctuel acepta marcas con hora real.
- Si aparece con la hora en que la enviaste: Ponctuel no deja registrar con hora real a usuarios normales. El programa igual funciona, pero las salidas por inactividad quedarían unos 15 minutos tarde. Avísame para ajustarlo.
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
| Ver cómo va mi día | Clic izquierdo, o **Resumen de hoy** | `ponctuel today` |
| Marcar entrada / salida ya | **Marcar entrada ahora** / **Marcar salida ahora** | `ponctuel in` / `ponctuel out` |
| Marcar con una hora pasada (me olvidé) | **Marcar con otra hora → Entrada a las… / Salida a las…** | `ponctuel in --at HH:mm` / `ponctuel out --at HH:mm` |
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
| 🎯 *Cumpliste las 8 horas de hoy* | Solo informativo. Llega una vez por día, cuando tus horas reales llegan a 8. Se desactiva con `"NotifyDailyTarget": false` en `config.json` |
| 🎙️ *Salida pospuesta* | Nada: el programa detectó una reunión, el micrófono o Teams y no te saca |
| 🔑 *Iniciá sesión en Ponctuel* | Toca **Iniciar sesión**. Tus marcas se guardan mientras tanto y no se pierden. Se repite cada 30 min hasta resolverlo |
| ⚠️ *No pude registrar tu entrada/salida* | Nada: se reintenta solo con la hora real |
| ⚠️ *Apagado inesperado con la entrada abierta* | Se cortó la luz o se apagó de golpe. Corre `ponctuel fix <fecha>` y elige qué hacer con ese rato |
| 🛑 *Ponctuel no está corriendo* | El programa se cerró y no pudo volver a abrirse solo. Mientras tanto marca en el portal y avísame |

### Cuándo marca solo

- Solo **de lunes a viernes, de 07:00 a 23:00**. Sábados, domingos y feriados no marca nada.
- **Entrada:** cuando empiezas a usar la computadora.
- **Salida:** tras 15 minutos sin tocar el teclado ni el mouse, con la **hora real** en que dejaste de usarla. No sale si estás en una reunión (micrófono, cámara o Teams ocupado), presentando, o si Claude Code o un build siguen trabajando, siempre dentro de un límite de tiempo razonable.
- **Bloquear la pantalla** (Win+L), suspender (también la suspensión moderna de la laptop) o apagar marca la salida al momento, con la hora de tu última actividad.
- **Escritorio remoto:** cerrar la conexión marca la salida solo si no te reconectas en 2 minutos (cerrar y abrir para cambiar de monitores no cuenta como irte).
- **Desbloquear o reconectarte** marca la entrada al momento, sin esperar a que uses el mouse.
- Si la jornada de un día quedó abierta (por ejemplo, la computadora se durmió antes de las 23:00), al día siguiente se cierra con la hora de tu última actividad de ese día.
- A las **23:00** cierra la jornada si quedó abierta.

Si cierras el programa desde **Salir**, deja de marcar hasta el próximo inicio de sesión y te lo recuerda. Para un rato sin marcar es mejor **Pausar automatización**.

---

## Pendientes que decides tú

- **Feriados:** el programa no marca sábados ni domingos, pero no sabe qué días son feriados. ¿Cargo yo los feriados de Bolivia de 2026 y 2027, o los vas agregando tú?
- **Permiso de la empresa:** conviene preguntar a RRHH o a IT si está permitido usar algo que marque automáticamente. Es una consulta tuya, no técnica.
