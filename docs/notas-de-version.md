Acta para Windows de 64 bits.

**Novedades de la 0.1.6**

- El chat muestra las respuestas con formato: negritas, listas y tablas de verdad, en vez de asteriscos y barras. Las tablas anchas se ven como fichas, una por fila. «Copiar» copia el texto limpio.
- Al leer en voz alta, los números de control («10.2.1.a») se dicen «10 punto 2 punto 1 punto a» y ya no como fechas; las listas numeradas se leen «primero, segundo…», las tablas fila a fila con el nombre de cada columna, y de una ruta solo se dice el nombre del archivo.
- Una respuesta larga se lee entera en voz alta (antes se cortaba tras unos dos minutos).

**Novedades de la 0.1.5**

- También se leen las conversaciones de Claude Code abiertas en una carpeta superior (por ejemplo, la carpeta de usuario) cuando trabajan con tu carpeta de trabajo.
- «¿Qué fue lo último que respondió Claude?» funciona aunque el dictado escriba «cloude», «cloud» o «claud», y el dictado ya recibe la pista para escribir «Claude».

**Novedades de la 0.1.4**

- El dictado corto se transcribe en la mitad de tiempo y el modelo se carga mientras hablas.
- «¿Qué fue lo último que respondió Claude?», «resúmeme la última respuesta de Claude» o «léemela»: el chat la cuenta o la lee en voz alta, sin los símbolos de formato. La ventana de la cita tiene «Leer en voz alta».

**Novedades de la 0.1.3**

- El chat lee también las conversaciones de Claude Code de tu carpeta de trabajo (solo lectura, sin salir del equipo) y cita lo que Claude respondió, aunque no esté en la bitácora. Se puede desactivar en Ajustes › Carpetas.
- Preguntar por un número de control («10.3.3», «10.4.1.a») encuentra justo lo que lo nombra.
- El chat entiende más formas de pedir un cambio de estado: «marque la 10.3.3 como terminada», «¿puedes marcarla como hecha?», «10.3.3 terminada».

**Novedades de la 0.1.2**

- El chat cambia el estado de las tareas cuando se lo dices: «el control 10.3.3 ya está terminado», «ya terminé el informe de Ana», «márcala como en curso». Dice qué cambió y se puede deshacer; si hay duda, pregunta cuál.
- Varias tareas pueden entrar como pasos de una sola: opción nueva en «Revisar y añadir…» (que también reúne las que ya se habían añadido sueltas) y botón «Unir tareas…» en el Tablero.
- Las casillas de una entrada de bitácora con `tarea:` se proponen como pasos de esa tarea.
- Los títulos que salían como rutas de archivo ahora usan la descripción o el nombre del archivo.

**Novedades de la 0.1.1**

- El Tablero propone las tareas que encuentra en la bitácora y en el contexto del proyecto aunque las entradas no tengan el campo `tarea:`: casillas `- [ ]`, listas bajo «Pendientes» o «Próximos pasos» y tablas con columna «Estado». Se revisan antes de añadirlas.
- Si el tablero está vacío, explica por qué y qué formatos reconoce.
- El chat responde a «¿qué tareas tengo?» y «¿están cargadas las tareas de la bitácora?» con el estado del tablero.


**Cómo usarla**

1. Descarga `Acta-v…-win-x64.zip`, haz clic derecho y elige **Extraer todo**.
2. Abre la carpeta `Acta` y haz doble clic en **Acta.exe**.
3. Si Windows muestra «Windows protegió su PC», pulsa **Más información** y **Ejecutar de todas formas** (la app aún no está firmada).
4. Sigue el asistente: elige tu carpeta de trabajo y deja que revise e instale lo que falte.

Dentro de la carpeta hay un archivo `LEEME.txt` con la guía rápida.

**Incluye**

- Tablero de tareas con dictado por voz.
- Chat local (texto y voz) que cita la bitácora, los documentos y las reuniones, con consulta puntual a Claude cuando falta un dato.
- Grabación de reuniones (pantalla o ventana, tu voz y el audio de la llamada), manual o programada.
- Transcripción con minutos, capturas, resumen y tareas propuestas.
- Borradores de mensajes con citas, capturas y clips.
- `acta-cli.exe` para preparar o programar reuniones desde Claude Code.

No usa servicios de pago ni sube tus datos.
