# Acta

Acta es una aplicación para Windows que te ayuda a llevar tu trabajo: organiza tus tareas (puedes dictarlas), responde preguntas sobre lo que ya se hizo citando de dónde sale cada dato, graba tus reuniones con tu voz y la de los demás, y te prepara mensajes con las citas y capturas de esas reuniones.

Todo funciona en tu equipo. Tus documentos, grabaciones e historial no se suben a ningún sitio.

## Para empezar

1. Descarga el archivo `Acta-v…-win-x64.zip` de la sección **Releases** de este repositorio.
2. Haz clic derecho sobre el archivo, elige **Extraer todo** y guarda la carpeta `Acta` donde quieras (por ejemplo, en Documentos). No hace falta instalar nada más.
3. Abre la carpeta y haz doble clic en **Acta.exe**.
4. La primera vez, Windows puede mostrar el aviso «Windows protegió su PC», porque la app no está firmada. Pulsa **Más información** y después **Ejecutar de todas formas**.

Necesitas Windows 10 (versión 2004 o posterior) o Windows 11 de 64 bits. Se recomiendan 8 GB de memoria y unos 5 GB libres para los componentes de voz y del asistente.

## La primera vez

Al abrirla, Acta te guía en cinco pasos:

1. **Carpetas.** Eliges tu carpeta de trabajo (la del proyecto, con tu bitácora y tus documentos) y dónde guardar las grabaciones. Acta solo lee la carpeta de trabajo: nunca cambia nada en ella.
2. **Equipo y componentes.** Revisa tu equipo y te dice qué falta y para qué sirve cada cosa. Antes de descargar algo te muestra el tamaño y te pide permiso; puedes cancelar y reintentar.
3. **Dispositivos.** Eliges tu micrófono, por dónde suena la app, y qué pantalla o ventana y qué audio se graban en las reuniones.
4. **Pruebas.** Compruebas que el asistente responde, que la voz se oye, que te entiende al hablar y que la grabación recoge la pantalla, tu voz y el audio de la llamada.
5. **Resumen.** Ves qué quedó listo y qué quedó limitado.

Puedes terminar aunque falten componentes opcionales. Lo que falte se instala después en **Ajustes › Diagnóstico**, y ahí mismo puedes repetir las comprobaciones.

## Qué puedes hacer

- **Tablero.** Crea tareas a mano o pulsa **Dictar tarea** y di, por ejemplo, «Crea una tarea para revisar el informe del cliente Ana el viernes». Acta te muestra lo que entendió para que lo corrijas antes de guardar.
- **Chat.** Escribe o pulsa el micrófono y pregunta: «¿Qué cambió en el punto A?», y luego «¿Por qué se hizo así?». Cada respuesta indica el archivo y la página, sección o minuto de donde sale. Si el motivo no está documentado, te lo dice y te ofrece **Consultar a Claude**.
- **Reuniones.** Prepara una reunión, pulsa **Grabar ahora** o programa que la grabación empiece sola un minuto antes. Mientras graba verás un indicador con botones para pausar, detener y marcar momentos.
- **Después de la reunión.** Tienes el video, la transcripción con minutos, las capturas, y un resumen con acuerdos, decisiones, pendientes y tareas propuestas, que revisas antes de pasarlas al tablero.
- **Mensajes.** Pide «Prepárame un mensaje para mi jefe sobre A, B y C. Incluye lo que acordamos sobre B y la captura donde se mostró el error». Obtienes un borrador editable con sus referencias al lado y un botón para copiar solo el mensaje. Tú decides cuándo y por dónde enviarlo.

## Tus datos

- La carpeta de trabajo se lee, pero no se modifica.
- Las grabaciones se guardan en la carpeta que elegiste.
- El tablero, el historial del chat, las transcripciones y los ajustes quedan en `%LOCALAPPDATA%\Acta`, en tu usuario de Windows.
- Acta no usa servicios de pago. Las consultas a Claude son opcionales: la app prepara la pregunta, tú la copias a Claude Code con tu propia cuenta y pegas la respuesta.
- Cada reunión muestra el espacio que ocupa. Puedes borrar el video o el audio y conservar la transcripción, el resumen y las capturas que elijas.

## Si algo no funciona

- **No graba el audio de la llamada o tu voz:** revisa **Ajustes › Dispositivos** y usa **Probar sonido** antes de la reunión.
- **El chat responde solo con extractos:** falta Ollama o su modelo. Instálalo en **Ajustes › Diagnóstico**.
- **No te entiende al dictar:** falta el modelo de transcripción, o conviene elegir uno más preciso en **Ajustes › Asistente y voz**.
- **La grabación programada no empezó:** Acta tiene que estar abierta a esa hora. La reunión te explica qué lo impidió.
- Los registros para diagnosticar problemas están en **Ajustes › Carpetas › Abrir registros**.

## Más información

- [Qué instala o descarga la app y qué pasos requieren tu intervención](docs/componentes.md)
- [Cómo debe estar organizada la carpeta de trabajo](docs/carpeta-de-trabajo.md)
- [Comando local para preparar reuniones desde Claude Code](docs/comando-local.md)
- [Compilar, probar y publicar una versión](docs/desarrollo.md)
