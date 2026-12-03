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

## Las conversaciones con Claude Code

Además de la carpeta de trabajo, Acta lee las conversaciones que Claude Code guarda en tu equipo para esa carpeta (`%USERPROFILE%\.claude\projects\…`): lo que respondió Claude, con el pedido al que contesta. Así el chat puede buscar y citar un análisis largo que Claude te dio aunque no haya quedado en la bitácora. La cita dice «Conversación con Claude Code», el título de la conversación y la fecha y hora de la respuesta; al pulsarla se abre la respuesta completa.

- Se leen las conversaciones abiertas en la carpeta de trabajo o en una subcarpeta suya. Si Claude Code se abrió en una carpeta superior (por ejemplo, la carpeta de usuario), solo se leen las conversaciones que trabajan con archivos de la carpeta de trabajo.
- Es de solo lectura: Acta no cambia esos archivos, no los copia fuera del índice local y nada sale del equipo.
- No se leen los resultados de las herramientas, el razonamiento interno ni los subagentes.
- Se actualiza sola mientras trabajas con Claude Code (con unos segundos de retraso).
- Las tareas del tablero no se sacan de las conversaciones; esas siguen viniendo del contexto y de la bitácora.
- Se desactiva en **Ajustes › Carpetas › Conversaciones de Claude Code**; al hacerlo se quitan del índice.

Cuando una entrada de bitácora anota `sesion_claude:`, esa conversación cuenta como fuente propia de la tarea.

Para oír lo que Claude acaba de contestar sin leerlo, di o escribe en el chat de Acta «¿qué fue lo último que respondió Claude?» (lo resume con el modelo local si la respuesta es larga), «resúmeme la última respuesta de Claude» o «léeme la última respuesta de Claude» (entera). En pantalla se ve con su formato (negritas, listas, tablas); en voz alta se dice sin símbolos y con los números de control deletreados («10 punto 2 punto 1»). Se lee en voz alta si tienes activado el altavoz del chat; la ventana de la cita también tiene **Leer en voz alta**.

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

### Una tarea con varios pasos

Si lo encontrado son partes de un mismo trabajo (por ejemplo, los controles de una auditoría), no hace falta tener una tarea por cada una:

- En **Revisar y añadir…**, marca «Son partes de un mismo trabajo: añadirlas como pasos de una sola tarea» y ponle nombre. Entran como subtareas de esa tarea. La casilla de debajo reúne ahí también las que ya habías añadido sueltas desde la carpeta de trabajo (y les deja un título legible si era la ruta de un archivo).
- Para las que ya están sueltas en el tablero, usa **Unir tareas…** (junto a «Agrupar por»): eliges cuáles y la tarea que las reúne.
- Si una entrada de bitácora lleva `tarea:` y `titulo_tarea:` en el encabezado, sus casillas se proponen directamente como pasos de esa tarea.

### Cambiar el estado desde el chat

Dilo o escríbelo como afirmación: «el control 10.3.3 ya está terminado», «ya terminé el informe de Ana», «esto está bloqueado» o, con la tarea abierta, «márcala como en curso». El chat cambia el estado, dice cuál era antes y deja un botón **Deshacer**. Si varias tareas coinciden, pregunta cuál. Una pregunta («¿ya está terminado?») no cambia nada: responde y dice cómo figura en el tablero.

### Para que Claude Code escriba la bitácora en este formato

Copia este bloque en el `CLAUDE.md` de tu carpeta de trabajo:

```markdown
## Bitácora

Lleva la bitácora en `.bitacora/`, un archivo por sesión de trabajo: `.bitacora/AAAA-MM-DD-tema.md`.

Reglas:

1. **Una tarea por encargo, no por paso.** Un encargo grande (por ejemplo «Evidencias del requisito 10») es UNA tarea con una clave fija (por ejemplo `REQ-10`). Sus partes (cada control, cada entregable) son pasos de esa tarea, no tareas nuevas. Usa siempre la misma clave y el mismo título en todas las entradas de ese encargo.
2. Cada entrada empieza con este encabezado:

       ---
       fecha: AAAA-MM-DD
       tarea: <clave del encargo, por ejemplo REQ-10>
       titulo_tarea: <título del encargo, siempre igual>
       cliente: <cliente>
       proyecto: <proyecto>
       sesion_claude: <id de esta sesión de Claude Code>
       ---

3. Después, estos apartados, con estos títulos exactos:
   - `## Qué se pidió`
   - `## Qué se hizo`
   - `## Por qué` (la razón de cada decisión; si no la sabes, escribe «No documentado», no la inventes)
   - `## Pasos` con una casilla por paso del encargo: `- [ ] 10.3.3: Descripción corta del paso` si falta y `- [x] 10.3.3: …` si está terminado. Empieza cada paso con su número o clave y describe qué hay que hacer; no pongas la ruta de un archivo como texto del paso.
4. En cada entrada nueva repite la lista completa de pasos con su estado actual (vale el de la entrada más reciente).
5. En `contexto-proyecto.md` describe el proyecto, pero no repitas ahí la lista de pasos en tablas con columna «Estado» ni en apartados «Pendientes»: el estado de los pasos vive en la bitácora.
6. No borres ni reescribas entradas anteriores.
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
