# Compilar, probar y publicar

## Requisitos

- Windows 10 2004 o posterior, o Windows 11, de 64 bits.
- SDK de .NET 10 (la versión exacta está fijada en `global.json`).
- Para las pruebas de equipo: FFmpeg en el PATH, una pantalla, una salida de audio y, si se quiere probar el asistente con modelo, Ollama con un modelo descargado.

## Estructura

| Carpeta | Contenido |
| --- | --- |
| `src/Acta.Core` | Toda la lógica: índice SQLite con búsqueda de texto completo, tablero, asistente, voz, grabación, reuniones, diagnóstico e instalación de componentes. |
| `src/Acta.App` | La ventana WPF (`Acta.exe`). |
| `src/Acta.Cli` | El comando local (`acta-cli.exe`). |
| `tests/Acta.Tests` | Pruebas unitarias (`Unidad`) y de equipo (`Equipo`). |
| `ejemplos/` | Proyecto y reunión ficticios que usan las pruebas y el modo de demostración. |

El repositorio no contiene datos de ningún usuario. Los documentos, historiales, grabaciones, ajustes y componentes descargados viven en `%LOCALAPPDATA%\Acta` y en las carpetas que cada persona elige.

## Compilar y ejecutar

```powershell
dotnet build Acta.slnx
dotnet run --project src/Acta.App
```

Modos útiles durante el desarrollo:

| Comando | Qué hace |
| --- | --- |
| `Acta.exe --demo` | Abre la app con el proyecto ficticio ya cargado, sin pasar por el asistente inicial. Usa `%LOCALAPPDATA%\Acta-Demo`. |
| `Acta.exe --capturas <carpeta>` | Recorre todas las pantallas con datos ficticios y guarda una imagen de cada una. Sirve para revisar cambios visuales. |
| Variable `ACTA_DATOS=<carpeta>` | Cambia la carpeta de datos de la app (por ejemplo, para probar la primera ejecución sin tocar tus datos). |
| Variable `ACTA_OLLAMA_EXE=<ruta>` | Simula que Ollama está en otra ruta. Con una ruta inexistente, simula que no está instalado. |

## Pruebas

```powershell
# Unitarias: sin hardware ni red. Segundos.
dotnet test --project tests/Acta.Tests/Acta.Tests.csproj --filter-trait "Categoria=Unidad"

# De equipo: graban la pantalla y el audio reales, usan la voz local, Whisper y Ollama. Varios minutos.
dotnet test --project tests/Acta.Tests/Acta.Tests.csproj --filter-trait "Categoria=Equipo" --output Detailed
```

Las pruebas de equipo graban durante unos segundos la pantalla principal, el micrófono y lo que suene en el equipo, y `RecordingTests` reproduce un tono de 4 segundos por la salida predeterminada: conviene no ejecutarlas durante una llamada. Lo grabado se borra al terminar cada prueba. La primera vez descargan el modelo de transcripción «Equilibrado» (181 MB) con el instalador de la propia app y lo dejan en `%TEMP%\acta-pruebas-cache`. Las que necesitan algo que el equipo no tiene (Ollama, una voz en español, FFmpeg) se omiten indicando el motivo.

Todas las pruebas usan el proyecto ficticio y una carpeta de datos temporal. Se ejecutan con la cultura `es-ES` para detectar errores de formato de números y fechas.

### Recorridos que cubren

| Recorrido | Prueba |
| --- | --- |
| Primera ejecución con Ollama ausente o apagado | `Unidad/SetupTests` |
| Primera ejecución con Ollama disponible y respuesta real del modelo | `Equipo/OllamaTests.Primera_ejecucion_con_Ollama_disponible` |
| Dictado y consulta de una tarea por voz, con repregunta | `Equipo/JourneyTests.Dictado_y_consulta_de_una_tarea_por_voz` |
| Repregunta con evidencia local y consulta a Claude cuando falta la razón | `Unidad/AssistantTests`, `Equipo/OllamaTests.Con_el_modelo_local_responde_citando_resume_y_redacta` |
| Grabación manual desde la app, con marca y pausa | `Equipo/JourneyTests.Grabacion_manual_desde_la_app_con_marca_y_pausa` |
| El archivo grabado se reproduce con micrófono y audio de la llamada (por aplicación y por sistema) | `Equipo/RecordingTests` |
| Grabación programada que empieza sola un minuto antes | `Equipo/JourneyTests.La_grabacion_programada_empieza_sola_un_minuto_antes` |
| Transcripción con capturas, resumen, mensaje con cita e imagen, clip, y borrado del video conservando la transcripción | `Equipo/JourneyTests.Reunion_grabada_transcripcion_capturas_resumen_mensaje_clip_y_borrado` |
| Comando local `acta-cli` | `Unidad/CliTests` |
| La carpeta de trabajo no se modifica; el índice sigue los cambios | `Unidad/IndexingTests` |

La prueba de la reunión grabada usa los componentes reales (FFmpeg, Whisper y la voz local) sobre una grabación generada: el guion de `ejemplos/reunion-ficticia/guion.md` dicho con la voz local, cada intervención en su segundo. Así el resultado no depende de lo que suene en el equipo mientras se ejecuta.

## Empaquetar

```powershell
.\empaquetar.ps1                 # usa la versión de Directory.Build.props
.\empaquetar.ps1 -Version 0.2.0  # o una versión concreta
```

El script ejecuta las pruebas unitarias, publica `Acta.exe` y `acta-cli.exe` con el runtime de .NET incluido (win-x64) y deja:

- `dist\Acta\`: la carpeta lista para usar, con `LEEME.txt` y los ejemplos ficticios.
- `dist\Acta-v<versión>-win-x64.zip` y su `.sha256`.

Quien recibe el paquete no necesita instalar .NET. El ejecutable no está firmado, así que Windows SmartScreen mostrará un aviso la primera vez (ver el README).

## Publicar en GitHub Releases

Opción automática: al subir una etiqueta `vX.Y.Z`, el flujo `.github/workflows/publicar.yml` compila, prueba, empaqueta y crea el Release con el `.zip`.

```powershell
git tag v0.1.0
git push origin v0.1.0
```

Opción manual, desde este equipo:

```powershell
.\empaquetar.ps1
gh release create v0.1.0 dist\Acta-v0.1.0-win-x64.zip dist\Acta-v0.1.0-win-x64.zip.sha256 --title "Acta v0.1.0" --notes-file docs\notas-de-version.md
```

El repositorio es privado: para que otra persona descargue el Release tiene que ser colaboradora del repositorio, o bien se le envía el `.zip` directamente.

## Decisiones técnicas

- **WPF sobre .NET 10 (LTS).** La interfaz está escrita en C# (sin XAML por pantalla) con un único diccionario de estilos, `Theme.xaml`.
- **SQLite con FTS5** para el índice y los datos de la app. La carpeta de trabajo se abre siempre en modo de solo lectura.
- **Grabación:** Windows.Graphics.Capture para la pantalla o ventana, WASAPI para el micrófono y para el audio de la llamada (por aplicación cuando Windows lo permite; si no, del sistema), y FFmpeg para codificar. El micrófono y la llamada se guardan también mezclados en la pista de audio del video.
- **Voz:** whisper.cpp (Whisper.net) para transcribir; voces de Windows o Piper para hablar. Ollama para redactar. Sin Ollama, la app responde con extractos y resume con reglas.
- **Claude:** en esta versión el puente es manual (copiar la pregunta y pegar la respuesta). Para la sesión que hizo la tarea se usa el flujo oficial `claude --resume <id> --fork-session`, que trabaja sobre una copia y no toca la sesión original. El historial de voz y del chat de Acta no se comparte con esas sesiones.
