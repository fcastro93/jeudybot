# Comando local: `acta-cli`

`acta-cli.exe` está en la misma carpeta que `Acta.exe`. Sirve para que Claude Code (o cualquier terminal) prepare o programe una reunión en Acta. El comando solo deja la reunión preparada: **la grabación la controla siempre la app**, que es la que tiene el indicador visible y los botones de pausar y detener.

## Uso

```
acta-cli reunion preparar --titulo "Texto" [opciones]
acta-cli reunion listar [--json]
acta-cli reunion cancelar <id> [--json]
acta-cli estado [--json]
acta-cli ayuda
```

Opciones de `reunion preparar`:

| Opción | Significado |
| --- | --- |
| `--titulo "Texto"` | Título de la reunión (obligatorio). |
| `--tipo <tipo>` | `diaria`, `semanal`, `cliente`, `incidente` u `otra`. |
| `--cliente "Nombre"` | Cliente relacionado. |
| `--proyecto "Nombre"` | Proyecto relacionado. |
| `--incidente "Clave"` | Incidente relacionado, por ejemplo `INC-204`. |
| `--tarea <clave o id>` | Tarea del tablero relacionada, por ejemplo `T-001`. |
| `--inicio "<fecha hora>"` | `"2026-12-03 15:00"`, `"15:00"` (hoy), `"mañana 9:30"` o `"viernes a las 10:00"`. |
| `--en-minutos <n>` | Alternativa a `--inicio`: empieza dentro de n minutos. |
| `--grabar` | Programa el inicio de la grabación un minuto antes. |
| `--anticipacion <seg>` | Segundos de anticipación (por defecto, 60). |
| `--notas "Texto"` | Notas de preparación. |
| `--abrir-app` | Abre Acta si no está abierta. |
| `--json` | Respuesta en JSON. |

## Qué responde

Siempre informa tres cosas: qué se preparó, a qué hora se intentará iniciar la grabación y qué falta.

```
> acta-cli reunion preparar --titulo "Seguimiento con Ana" --tipo cliente --cliente "Ana Morales" --tarea T-001 --inicio "15:11" --grabar

PREPARADO
  - Reunión «Seguimiento con Ana» (cliente) guardada en Acta con el número 5.
  - Inicio previsto: hoy a las 15:11.
  - Vinculada a: cliente Ana Morales, proyecto Portal de facturación, tarea «Informe trimestral para Ana Morales».
  - Pendientes relacionados (4): Corregir facturas duplicadas al importar lotes; Validar las cifras del punto C; …
  - Documentos relacionados (6): .bitacora/2026-11-16-informe-punto-a.md, documentos/requisitos-informe.md, …

GRABACIÓN
  - Acta intentará iniciar la grabación hoy a las 15:10 (un minuto antes del inicio).
  - Video: Pantalla 2 (principal) · 2560×1440
  - Micrófono (tu voz): Micrófono de los auriculares
  - Audio de la llamada: Todo el audio del sistema

FALTA
  - Nada.

AVISOS
  - Se grabará todo lo que suene en el equipo (notificaciones y otras aplicaciones incluidas).
```

Con la app cerrada, el mismo comando termina con código 2 y explica qué falta:

```
FALTA
  - Acta no está abierta: la grabación solo empieza si la app está abierta a las 15:38. Ábrela (o repite el comando con --abrir-app).
```

Lo mismo ocurre si no se eligió qué pantalla grabar o no hay micrófono: aparece en `FALTA`, el comando termina con código 2 y la reunión queda preparada para completarla desde la app.

Códigos de salida: `0` listo, `1` uso incorrecto, `2` preparada pero falta algo.

Con `--json` la respuesta tiene las claves `ok`, `reunion`, `preparado`, `grabacion` (con `programada` e `intento_inicio`), `falta`, `avisos` y `app_abierta`.

## Condiciones para que la grabación programada empiece

- Acta tiene que estar abierta a la hora de inicio (usa `--abrir-app` si no lo está).
- En **Ajustes › Dispositivos** debe estar elegida la pantalla o ventana que se graba.
- Si a esa hora Windows o una fuente lo impiden (la ventana está cerrada o minimizada, no hay micrófono…), la reunión queda marcada como «fallida» con la explicación de qué lo impidió, y Acta muestra un aviso.

## Para el `CLAUDE.md` de tu proyecto

Copia este bloque en el `CLAUDE.md` de tu carpeta de trabajo y ajusta la ruta:

```markdown
## Reuniones con Acta

Para preparar o programar una reunión usa el comando local de Acta. No grabes ni controles la grabación por otros medios: la grabación la maneja la app.

- Preparar y programar la grabación un minuto antes:
  `& "C:\ruta\a\Acta\acta-cli.exe" reunion preparar --titulo "<título>" --tipo <diaria|semanal|cliente|incidente|otra> --cliente "<cliente>" --tarea <clave> --inicio "<AAAA-MM-DD HH:MM>" --grabar --abrir-app --json`
- Ver lo programado: `acta-cli reunion listar --json`
- Cancelar: `acta-cli reunion cancelar <id>`

Después de ejecutarlo, dime qué quedó preparado, a qué hora se intentará iniciar la grabación y qué falta (campo `falta`).
```
