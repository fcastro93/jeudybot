# Qué instala o descarga Acta

El paquete de Releases ya incluye la aplicación, el runtime de .NET y el motor de transcripción (whisper.cpp). No se instala nada al descomprimirlo y no pide permisos de administrador.

Lo demás lo ofrece el asistente de configuración inicial (y después **Ajustes › Diagnóstico**). Las reglas son siempre las mismas:

- Si un componente ya está en el equipo y funciona, se reutiliza y no se ofrece instalarlo.
- Antes de cada descarga se muestra el origen y el tamaño (cuando la fuente lo informa) y se pide confirmación.
- Toda descarga se puede cancelar y reintentar; una descarga interrumpida continúa donde quedó.
- Los archivos con suma publicada se verifican con SHA-256 antes de usarse.
- Lo que descarga la app queda en `%LOCALAPPDATA%\Acta\componentes`. No cambia el PATH ni el registro de Windows.

## Indispensable

| Comprobación | Qué pasa si falla |
| --- | --- |
| Windows 10 versión 2004 (compilación 19041) o posterior, 64 bits | La app no puede trabajar. Abre Windows Update para que actualices. |
| Carpeta de trabajo elegida y legible | No se puede terminar la configuración hasta elegirla. |
| Carpeta de grabaciones con permiso de escritura | Ídem. No puede estar dentro de la carpeta de trabajo. |

## Opcional: cada componente activa una función

| Componente | Para qué sirve | Cómo se instala | ¿Requiere tu intervención? |
| --- | --- | --- | --- |
| **Ollama** | Respuestas redactadas en el chat, resumen de reuniones y borradores | La app descarga `OllamaSetup.exe` desde ollama.com y abre el instalador oficial | **Sí:** pulsar «Install» en el instalador y volver a «Volver a comprobar» |
| **Modelo de chat** (de 0,8 a 8,1 GB según la memoria del equipo) | Calidad de las respuestas | Lo descarga Ollama desde la app, con progreso | No, solo confirmar |
| **Modelo de transcripción en español** (57 MB, 181 MB o 547 MB) | Dictado, preguntas por voz y transcripción de reuniones | Descarga directa desde el repositorio de whisper.cpp en Hugging Face | No, solo confirmar |
| **Visual C++ Redistributable** | Lo necesita el motor de transcripción en equipos que no lo tengan | La app abre la descarga oficial de Microsoft | **Sí:** ejecutar el instalador (pide administrador) y reiniciar la app |
| **Voz en español** | Leer las respuestas en voz alta | Si Windows ya tiene una voz en español, se usa esa. Si no: Piper (21 MB) más una voz (unos 60 MB), que descarga la app | Piper: no. Añadir una voz de Windows: **sí**, desde Configuración › Hora e idioma › Voz |
| **FFmpeg** | Grabar reuniones, transcribirlas, clips y capturas | Si ya está en el PATH se reutiliza. Si no, la app descarga la compilación «essentials» de gyan.dev (enlazada desde ffmpeg.org) y extrae `ffmpeg.exe` | No, solo confirmar |
| **Micrófono** | Tu voz en reuniones y dictados | Es un dispositivo de Windows | **Sí**, si Windows tiene bloqueado el acceso al micrófono: la app abre la pantalla de privacidad |
| **Audio de la llamada** | La voz de los demás en la grabación | Función de Windows | No |
| **Claude Code** | Abrir las consultas a Claude directamente en una terminal | La app muestra los pasos de la instalación oficial | **Sí:** instalarlo e iniciar sesión con tu cuenta. Sin él, la app copia la pregunta para pegarla donde uses Claude |

## Modelos según el equipo

El asistente recomienda un modelo según la memoria y los núcleos del equipo y siempre ofrece opciones más ligeras.

| Memoria | Modelo de chat recomendado | Tamaño |
| --- | --- | --- |
| Menos de 8 GB | gemma3:1b | 0,8 GB |
| 8 GB | llama3.2:3b | 2,0 GB |
| 12 GB | gemma3:4b | 3,3 GB |
| 16 a 47 GB | qwen2.5:7b | 4,7 GB |
| 48 GB o más | gemma3:12b | 8,1 GB |

| Equipo | Modelo de transcripción recomendado | Tamaño |
| --- | --- | --- |
| Menos de 8 GB o menos de 4 núcleos | Ligero (`ggml-base-q5_1`) | 57 MB |
| 8 GB y 4 núcleos | Equilibrado (`ggml-small-q5_1`) | 181 MB |
| 16 GB y 8 núcleos | Preciso (`ggml-large-v3-turbo-q5_0`) | 547 MB |

Si Ollama ya tiene descargado un modelo adecuado, se usa ese y no se descarga otro.

## Pruebas reales después de instalar

En el paso «Pruebas» del asistente y en **Ajustes › Diagnóstico**:

- **Respuesta del asistente local:** se le pide a Ollama una respuesta corta con el modelo elegido.
- **Voz local:** se dice una frase por la salida de audio elegida.
- **Transcripción en español:** se transcribe una frase conocida (generada con la voz local) y se compara, o se transcribe lo que digas durante 5 segundos.
- **Grabación de prueba:** se graban unos segundos de la pantalla o ventana elegida, el micrófono y el audio de la llamada, y se informa qué se oyó en cada pista.

## Sin conexión

Una vez descargados los modelos, el tablero, las consultas, la voz, la transcripción, la grabación y el resumen local funcionan sin Internet. Solo necesitan conexión las descargas y las consultas a Claude.

## Audio de la llamada: aplicación o sistema

En Windows 10 2004 o posterior, Acta puede grabar solo el sonido de la aplicación de la reunión (Teams, Zoom, el navegador…). Si esa opción no está disponible, o la aplicación elegida no está abierta al empezar, se graba todo el audio del sistema, y la app lo avisa **antes** de iniciar la grabación.

## Servicios de pago

Acta no llama a ninguna API de pago y no guarda credenciales. «Consultar a Claude» y «Analizar con Claude» preparan el texto y los archivos para que los revises; tú los llevas a Claude Code con tu propia cuenta y pegas la respuesta en la app.
