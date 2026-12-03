# La carpeta de trabajo

Acta lee la carpeta de trabajo que elijas y **nunca escribe en ella**: no crea, cambia ni borra archivos. El índice de búsqueda, el tablero y todo lo demás quedan en `%LOCALAPPDATA%\Acta`.

Un ejemplo completo, con datos ficticios, está en [`ejemplos/proyecto-ficticio`](../ejemplos/proyecto-ficticio).

## Qué se lee

| Archivo o carpeta | Uso |
| --- | --- |
| `contexto-proyecto.md` | Contexto general: quién es quién, qué se está haciendo. Ayuda a reconocer clientes y nombres al dictar. |
| `.bitacora/*.md` | Una entrada por sesión de trabajo: qué se pidió, qué se hizo y por qué. |
| Carpetas `entregables…` o `deliverables…` | Se tratan como entregables. |
| El resto de archivos `.md`, `.markdown`, `.txt` y `.pdf` | Documentos de apoyo. |

Los PDF se leen si tienen texto extraíble (los escaneados sin texto se omiten y la app lo indica). No se leen las carpetas `node_modules`, `bin`, `obj` ni `__pycache__`.

Cuando añades, cambias o borras un archivo, el índice se actualiza solo. También puedes forzarlo en **Ajustes › Carpetas › Volver a leer ahora**.

## Formato de una entrada de bitácora

```markdown
---
fecha: 2026-11-16
tarea: T-001
titulo_tarea: Informe trimestral para Ana Morales
cliente: Ana Morales
proyecto: Portal de facturación
incidente: INC-204
sesion_claude: 7c1d2e3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f
---
# Informe trimestral: ajuste del punto A

## Qué se pidió
…

## Qué se hizo
…

## Por qué
…
```

Todos los campos son opcionales. La app aprovecha los que encuentre:

- **`tarea`** (o `clave`, `id_tarea`) y **`titulo_tarea`**: relacionan la entrada con una tarea del tablero. El tablero ofrece crear las tareas que aparezcan en la bitácora y aún no existan.
- **`cliente`**, **`proyecto`**, **`incidente`**, **`fecha`**: sirven para agrupar y filtrar.
- **`sesion_claude`** (o `sesion`, `session_id`): el identificador de la sesión de Claude Code que hizo el trabajo. Con él, «Consultar a Claude» prepara la pregunta para una **copia** de esa sesión. Si falta, la consulta se prepara para una sesión nueva con las referencias de la tarea, y la app lo dice.

Los mismos datos también se reconocen escritos en las primeras líneas del archivo, por ejemplo `**Tarea:** T-002` o `Sesión: <id>`.

## Cómo llegan las tareas al tablero

Acta no carga tareas por su cuenta. Cuando encuentra tareas en `contexto-proyecto.md` o en `.bitacora` que no están en el tablero, muestra un aviso en el Tablero con el botón **Revisar y añadir…**: ahí marcas cuáles quieres. Las pendientes vienen marcadas y las ya hechas, sin marcar. Si marcas «No volver a proponer las que deje sin marcar» (o pulsas **Solo descartar**), las demás dejan de proponerse.

Reconoce tareas escritas de cualquiera de estas formas:

| Forma | Ejemplo |
| --- | --- |
| Campo `tarea:` o `titulo_tarea:` en el encabezado de una entrada | `tarea: T-001` |
| Casillas, en cualquier apartado | `- [ ] Capturar la pantalla de retención` / `- [x] Pedir acceso` |
| Lista bajo un apartado llamado «Pendientes», «Tareas», «Próximos pasos», «Por hacer» o parecido | `## Pendientes` seguido de `- Validar la hora de los servidores` |
| Tabla con una columna «Estado» | `| Control | Descripción | Estado |` |

En las tablas, la columna «Control», «ID» o «Clave» se antepone al título (`10.4.1: Revisión diaria de alertas`), y la tarea se da por hecha si el estado dice «Hecho», «Completado», «Cumple», «Cerrado» o similar. Una clave al principio, como `EV-12:`, se guarda como clave de la tarea.

No se toman como tareas las listas de otros apartados (descripciones, trabajo ya contado), los elementos sangrados bajo otro ni lo que está dentro de bloques de código.

También puedes preguntar en el chat «¿qué tareas tengo?» o «¿están cargadas las tareas de la bitácora?»: responde con lo que hay en el tablero y con lo que queda por añadir.

### Para que Claude Code escriba la bitácora en este formato

Copia este bloque en el `CLAUDE.md` de tu carpeta de trabajo:

```markdown
## Bitácora

Al terminar cada sesión de trabajo, añade una entrada en `.bitacora/AAAA-MM-DD-tema.md` con este encabezado:

    ---
    fecha: AAAA-MM-DD
    tarea: <clave, por ejemplo T-001>
    titulo_tarea: <título de la tarea>
    cliente: <cliente>
    proyecto: <proyecto>
    sesion_claude: <id de esta sesión>
    ---

y tres apartados: `## Qué se pidió`, `## Qué se hizo` y `## Por qué`. Si quedan cosas por hacer, añade `## Pendientes` con una casilla por tarea (`- [ ] …`) y marca `- [x]` las que se vayan cerrando.
```

## Cómo se distingue lo pedido, lo hecho y la razón

Por el título de cada apartado:

| Si el título contiene… | Se considera |
| --- | --- |
| «pidió», «pedido», «solicitud», «requerimiento», «objetivo» | Lo que se pidió |
| «se hizo», «hecho», «cambios», «implementación», «resultado», «solución» | Lo que se hizo |
| «por qué», «razón», «motivo», «justificación», «criterio», «decisión» | La razón documentada |

Si una entrada no tiene un apartado con la razón, el asistente responde con lo que sí pudo comprobar, avisa de que el motivo no está documentado y ofrece **Consultar a Claude**. No inventa motivos.

## Cómo se citan las fuentes

- Markdown y texto: archivo y apartado (por ejemplo, `.bitacora/2026-11-16-informe-punto-a.md › Por qué`).
- PDF: archivo y página.
- Reuniones: título de la reunión y minuto. Al pulsar la cita se abre la grabación en ese momento.
