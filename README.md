# Onda Studio 2.0 (nativo, C# + WinUI 3)

Grabador y editor multipista para Windows 11, con pistas MIDI. Usa WinUI 3 para la interfaz,
Win2D para dibujar, NAudio 3 para el audio (WASAPI compartido y exclusivo, ASIO dúplex y
teclados MIDI) y MeltySynth para tocar SoundFonts (.sf2).

## Cómo abrirlo

- Doble clic en **`Iniciar Onda Studio.cmd`**: compila lo que haga falta y abre la app.
- O abre **`OndaStudio.slnx`** en Visual Studio 2026, elige la plataforma **x64** y pulsa F5.

Al abrirse, Onda Studio muestra una ventana de carga mientras prepara el proyecto y el audio.

Requisitos: .NET SDK 10 o posterior. Los paquetes NuGet vienen de nuget.org; el
`nuget.config` de esta carpeta lo habilita solo para esta solución.

## Estructura

```
OndaStudio/
├─ OndaStudio.slnx · Directory.Build.props · nuget.config · Iniciar Onda Studio.cmd
├─ src/
│  ├─ OndaStudio.Core/            Lógica pura, sin Windows ni NAudio (se prueba fácil)
│  │  ├─ Audio/                     WAV en streaming y su reparación, picos, conversión, efectos (ClipDsp)
│  │  ├─ Editing/                   Historial (50 pasos), ediciones de clips y presets de edición
│  │  ├─ Midi/MidiCore.cs           Instrumentos GM, programación de notas, grabador MIDI, cuantizar
│  │  ├─ Mixing/Mixing.cs           Ley de paneo, búfer circular sin bloqueos, tempo, metrónomo
│  │  ├─ Project/ProjectModel.cs    Proyecto, pistas, clips y notas (.onda en JSON)
│  │  └─ Project/Routing.cs         Salidas y envíos entre pistas, sin ciclos
│  ├─ OndaStudio.Audio/           Motor de audio (NAudio 3)
│  │  ├─ Engine/AudioEngine.cs      Mezcla, transporte, lectura desde disco, grabación compensada
│  │  ├─ Engine/EngineParts.cs      Mapa reloj↔línea de tiempo, lector de pistas, escritor de tomas
│  │  ├─ Engine/MixGraph.cs         Grafo de mezcla pistas → buses → Master (reproducción y exportación)
│  │  ├─ Input/WasapiInput.cs       Captura WASAPI (compartida o exclusiva, RAW, marcas QPC)
│  │  ├─ Output/WasapiOutput.cs     Salida WASAPI propia (reloj maestro del motor)
│  │  ├─ Devices/AsioDuplexDevice   ASIO con entrada y salida en el mismo ciclo
│  │  ├─ Devices/SimulatedAudioDevice  Dispositivo simulado con lazo salida→entrada (pruebas)
│  │  ├─ Files/AudioFiles.cs        Detectar, importar y exportar audio con FFmpeg
│  │  ├─ Midi/                      Sintetizadores (SoundFont e integrado), teclados MIDI, archivos .mid
│  │  └─ DeviceCatalog.cs, Engine/RecordingFiles.cs, Engine/PeakMeter.cs
│  └─ OndaStudio.App/             Interfaz WinUI 3
│     ├─ MainWindow.xaml(.cs)       Transporte, zoom, vistas y diálogos
│     ├─ ViewModels/                Ventana principal y pistas (MVVM)
│     ├─ Controls/                  Línea de tiempo, editor de onda, cabeceras, panel lateral, piano roll y medidores
│     └─ Services/                  Preferencias, registro, autoprueba, captura de pantalla
├─ tools/                          ffmpeg.exe y ffprobe.exe (conversión de formatos)
└─ tests/OndaStudio.Tests/        Pruebas xUnit (núcleo, motor, edición, MIDI, hardware opcional)
```

## Onda Studio 2.0

El plan por fases está en [PLAN_V2.md](PLAN_V2.md). La fase 1 trae:

- **Dos vistas** (arriba a la izquierda o **F12**): multipista y edición de onda. Doble clic en
  un clip de audio abre su onda.
- **Barra compacta**: inicio, detener, reproducir, pausa, bucle y grabar; zoom horizontal,
  vertical, a la selección y ver todo; reloj grande y medidores del master.
- **Pistas compactas** con R, S, M, FX y candado siempre a la vista, y pestañas **Vol**,
  **EQ** (tres bandas por pista, en vivo y al exportar) y **Bus**.
- **Panel lateral**: Archivos (con filtros, Auto-Play y arrastrar a una pista), Efectos y
  Favoritos.
- **Directo sobre el clip**: tiradores de fundido en las esquinas (clic derecho: lineal,
  logarítmica, exponencial o en S) y línea de ganancia arrastrable (Mayús: fino), con aviso de
  saturación. Doble clic en un control o valor para teclearlo.
- **Proyectos `.onda`**: los `.ondaproj` se abren y se convierten, conservando el original.
  *Guardar como* copia el proyecto con sus archivos.

La fase 2 está en curso. Ya está el bloque 1:

- **Monitoreo de entrada** (botón de audífonos de cada pista de audio): oyes el micrófono a
  través de la pista, con su EQ, volumen, paneo, M y S, parado, reproduciendo o grabando. Usa
  audífonos para evitar el acople. No se guarda con el proyecto: al abrirlo, el micrófono no
  suena de golpe.
- En **ASIO** la entrada se oye en el mismo ciclo del driver, sin retraso extra. En **WASAPI**
  (entrada y salida separadas) se guarda un colchón de un búfer de entrada y se corrige solo si
  los relojes se separan.
- **Latencia en la barra de estado** (abajo a la derecha): salida, entrada + salida, o
  «Monitoreo» con lo que tarda tu voz en llegar a los audífonos. Pasa el ratón para ver el
  detalle.
- **Búfer automático**: empieza en el mínimo del dispositivo y sube un escalón si hay varios
  cortes seguidos. El tamaño encontrado se recuerda para ese equipo.
- El botón **Audio** de la barra vuelve a abrir los ajustes de audio, grabación y MIDI.

Y el bloque 2, **buses y grupos**:

- **Pistas › Agregar bus auxiliar** (o «+ Pista»): un bus suma los envíos que recibe. Sirve
  para un efecto compartido como la reverb. El bus tiene rack, EQ, volumen,
  paneo, silencio y solo.
- **Agregar grupo**: suma varias pistas en una. La pista seleccionada sale por el grupo nuevo;
  elige el grupo en el **Out** de las demás.
- **Out** (pestaña Vol): Master, un bus o un grupo. Solo aparecen los destinos que no forman un
  ciclo, y el proyecto los vuelve a comprobar al abrir.
- **Envíos** (pestaña Bus): elige el bus, actívalo con **On**, ajusta el nivel (doble clic para
  teclearlo) y marca **Pre** si no debe seguir al volumen de la pista. «+ Bus» crea un bus y le
  envía la pista en un paso.
- **Solo**: una pista en solo se sigue oyendo por sus buses y grupos; un grupo en solo hace
  sonar sus pistas.
- La **exportación** usa el mismo grafo de mezcla que la reproducción: suena igual.
- Cambiar el ruteo mientras suena no detiene la reproducción, y volumen, paneo, M, S y envíos
  cambian en una rampa de pocos milisegundos (sin chasquidos).
- Los proyectos pasan al formato 5; los anteriores abren sin cambios.

El bloque 3 añade **automatización con nodos**:

- En Multipista, abre **Pistas › Automatización de pista** o **Editar › Automatización de clip** y
  elige **Volumen**, **Paneo** o **Wet/Dry**. También están en el menú de clic derecho de la línea de tiempo.
- Haz clic para añadir un nodo y arrástralo para moverlo. Con clic derecho puedes teclear su valor o
  eliminarlo. **Esc** cierra la curva. Los cambios se guardan en el proyecto y se deshacen con **Ctrl+Z**.
- Las curvas de pista siguen la línea de tiempo y funcionan también en pistas MIDI, buses y grupos.
  Las curvas de clip de audio viajan con el contenido. **Wet/Dry** controla cuánto EQ y rack de pista o cuánto EQ y
  compresor del clip se escucha. Las curvas se aplican tanto al reproducir como al exportar.

El bloque 4 añade **fundidos cruzados**.

- Superpón el final de un clip de audio con el principio de otro en la misma pista. El fundido aparece
  en una franja violeta bajo las ondas.
- Arrastra el tirador para acortar o alargar la transición. Con clic derecho puedes elegir la curva,
  escribir su duración en milisegundos o volver a sumar ambos clips. Los ajustes se guardan con el proyecto.
- Al abrir proyectos anteriores, los solapes guardados conservan su mezcla. Para aplicarles un fundido,
  haz clic derecho en la parte inferior del solape y elige **Activar fundido cruzado**. Al grabar encima, la toma nueva
  sigue reemplazando el tramo anterior.

### Edición de onda por muestra

- En **Edición** (F12), pulsa **Muestras** para ver los puntos individuales. **←/→** mueve el cursor
  una muestra y **Mayús+←/→** extiende la selección. Doble clic en **Desde** o **Hasta** para teclear el
  número de muestra. El límite **Hasta** queda fuera de la selección.
- **Ctrl+X** corta, **Ctrl+C** copia y **Ctrl+V** pega en el cursor o reemplaza la selección.
  **Supr** elimina la selección y cierra el hueco dentro del tramo. **M** silencia la selección.
  **Ctrl+Mayús+V** suma al audio existente desde el cursor o desde el principio de la selección.
- **Rack…**, **Normalizar** y los presets procesan el rango seleccionado. Los archivos de origen
  se conservan, y cada edición se deshace con **Ctrl+Z**.
- Alterna entre **Onda**, **Espectrograma** y **Dividida** con el selector. **FFT…** abre un analizador
  flotante que sigue el cursor o el cabezal y muestra el pico en Hz y dBFS.

### Rack de efectos

- Pulsa **FX** en una pista de audio, MIDI, bus o grupo. Agrega, reordena o quita efectos en la
  ventana flotante. Los cambios se escuchan en directo y se guardan con el proyecto.
- Cambia entre **Vista gráfica** y **Vista numérica rápida**. Usa **Preescuchar en bucle** y los
  controles de bypass para comparar el sonido. Los medidores muestran la entrada, la salida y la
  reducción de ganancia durante el procesamiento en tiempo real.
- Para procesar un fragmento, selecciona un intervalo en el editor de onda y pulsa **Rack…**.
  **Aplicar a la selección** escribe un WAV nuevo y conserva las fuentes. Puedes deshacer el cambio
  con **Ctrl+Z**. **Time Stretch** y **Ajustar loop al BPM** ajustan la duración de este tramo.
  La preescucha de estos cambios de duración usa la salida predeterminada de Windows.
- Para capturar un perfil de ruido, selecciona un tramo donde solo se oiga ese ruido. Abre la
  reducción de ruido y pulsa **Capturar perfil de la selección**. Puedes editar las bandas en la
  gráfica y guardar el perfil junto con la cadena en **Favoritos**.
- Los efectos espectrales y de tono introducen latencia de procesamiento en tiempo real.
  Tenlo en cuenta al mezclar una señal con una copia enviada por otra ruta.

### Video de referencia

Usa **Archivo → Importar video de referencia**, arrastra un video a la multipista o colócalo
desde **Archivos**. El proyecto guarda una copia H.264 silenciosa y conserva el archivo original.
Hay un carril de referencia por proyecto. Puedes moverlo con el ratón y abrir el visor desde
**Ver → Video de referencia**.
El visor sigue el cursor y el reloj de audio durante la reproducción y los bucles. **Guardar como**
copia también el video de referencia. El sonido se trabaja por separado con **Importar audio o MIDI**.

### Procesamiento por lotes

Abre **Archivo → Procesar archivos por lotes**, agrega los audios, elige la carpeta de destino y
selecciona WAV, MP3, FLAC u Ogg. Puedes aplicar una cadena de Favoritos, ajustar la frecuencia y
normalizar la sonoridad. La protección a −1 dBTP actúa antes de codificar. Si limita la ganancia,
el resultado puede quedar por debajo del objetivo de LUFS. El lote muestra el resultado por archivo,
continúa después de errores y conserva las salidas completadas al cancelar.

### Sonoridad del máster

El máster muestra la sonoridad integrada en LUFS y el pico real en dBTP de la mezcla que pasa
por el transporte. Al señalar la lectura aparecen también las ventanas de 400 ms y 3 s.
La medición excluye el metrónomo y se reinicia al hacer clic en las barras.
[ITU-R BS.1770-5](https://www.itu.int/rec/R-REC-BS.1770-5-202311-I) · [EBU R 128](https://tech.ebu.ch/publications/r128)

### Efectos VST3

- Abre **FX → Agregar efecto → VST3** en una pista o un bus. Escanea las carpetas de VST3 de Windows
  o elige la carpeta donde tienes el efecto. El catálogo se guarda en este equipo.
- **Abrir editor** muestra la interfaz del plugin. **Parámetros** ofrece los controles numéricos que
  publica el efecto. **Guardar estado** y **Ctrl+S** incorporan sus ajustes al archivo `.onda`.
- Cada efecto tiene su propio proceso. Si se cierra o deja de responder, la reproducción sigue
  con la señal original. Para exportar, la app procesa los efectos activos con su estado guardado
  y reporta un error si un efecto activo falta o falla.
- El host admite el efecto principal de cada módulo VST3 de Windows x64 con entrada y salida
  mono o estéreo. El puente en vivo añade 1024 muestras por instancia. Esa latencia puede
  desfasar rutas paralelas.

El resto de este documento describe la base (versión 1).

## Fases de la versión 1

| Fase | Contenido | Estado |
|---|---|---|
| 1 | Base y motor: grabar y reproducir directo a disco, medidor y onda en tiempo real | Lista |
| 2 | Multipista, controles por pista, mezcla en tiempo real, compensación de latencia, metrónomo | Lista |
| 3 | Edición de clips, efectos, exportación WAV/MP3/FLAC/OGG | Lista (revisada) |
| 4 | MIDI: entrada, pistas, SoundFont y Piano Roll · flechas · presets de edición | **Para probar** |

## La ventana

- **Arriba, el menú** (Archivo, Editar, Pistas, MIDI, Ver, Ayuda) con las acciones de proyecto
  y las ayudas «Cómo grabar», «Cómo editar y exportar» y «Cómo usar MIDI».
- **La barra principal** tiene lo que se usa todo el tiempo:
  - **Reproducir** y **Grabar**, grandes y con texto.
  - El reloj con compás y tiempo.
  - El **tempo**, que se cambia desde su desplegable. Incluye «marcar el tempo» con clics.
  - El **Clic**: el botón lo enciende y su flecha abre el volumen y el conteo previo.
- **Los ajustes están en desplegables**, a la derecha de la barra:
  - **Grabación**: calidad, frecuencia del proyecto y límite de tiempo.
  - **Audio**: micrófono, salida, **teclado MIDI** y **sonido de las pistas MIDI** (SoundFont
    o integrado). Las opciones avanzadas (sistema, búfer, panel ASIO y ajuste fino de
    latencia) quedan plegadas.
- **Grabar es directo**: si ninguna pista está armada, se arma sola la seleccionada; si no
  hay pistas, se crea una.
- **Volver a grabar actualiza la misma pista**: la toma nueva **reemplaza** el tramo que
  ocupa (no se superpone ni se mezcla con la anterior); lo que había antes y después se
  conserva. Mientras grabas, la toma vieja suena hasta el punto de grabación (para entrar a
  tiempo) y desde ahí se calla y se va borrando en pantalla. Ctrl+Z recupera la anterior: los
  archivos nunca se borran. Vale igual para pistas MIDI.
- **Siempre dentro de la pantalla**: se abre donde la dejaste (si ese lugar sigue visible),
  centrada si cabe, o maximizada si la pantalla es más chica (por ejemplo 1920 × 1080 al
  150 %), sin tapar la barra de tareas. En ventanas angostas, Grabación y Audio muestran solo
  su ícono.
- Mientras no haya nada grabado, una guía de 3 pasos explica cómo empezar.
- El nivel general (master) se ve abajo a la derecha.

## Fase 4: MIDI

**Teclado MIDI**
- Se elige en **Audio › Teclado MIDI** (se recuerda por nombre). Cualquier teclado o
  controlador USB que Windows reconozca.
- Lo que tocas suena en la **pista MIDI armada** (●) o, si no hay ninguna, en la
  **seleccionada**. Así puedes probar sonidos sin grabar.

**Pistas MIDI**
- *Pistas › Agregar pista MIDI* (Ctrl+Mayús+T) o *MIDI › Agregar pista de batería*.
- Cada pista elige su **instrumento** en la cabecera (piano, órganos, guitarras, bajos,
  cuerdas, metales, vientos, sintetizadores, pads y batería General MIDI).
- Volumen, paneo, M, S, medidor, mover, dividir, duplicar, copiar y deshacer funcionan igual
  que en las pistas de audio.

**Grabar MIDI**
- Arma la pista MIDI y pulsa **Grabar** (R). El micrófono no se abre si solo grabas MIDI.
- Cada nota se coloca **donde la estabas escuchando**: el motor convierte el instante en que
  llega la nota a la posición que sonaba (la misma compensación de latencia que el audio).
- El **pedal de sostén** alarga las notas. Las notas tocadas apenas antes del punto de
  grabación (anticipando el tiempo) entran en él; las del conteo previo se descartan.
- Puedes grabar audio y MIDI a la vez (por ejemplo, voz y teclado).

**Sonido**
- **Sintetizador integrado**: funciona sin instalar nada (modelos por familia de
  instrumentos y una batería sintetizada).
- **SoundFont (.sf2)**: *MIDI › Elegir SoundFont* o arrastra el archivo a la ventana. Con un
  SoundFont General MIDI los instrumentos suenan realistas (motor MeltySynth, con reverb y
  chorus). Se recuerda para la próxima vez.

**Editor de notas (piano roll)**
- Se abre con **doble clic** en un clip MIDI, con **E** o con el botón **Notas**. Doble clic
  en una pista MIDI vacía crea un clip de 4 compases.
- **Clic** escribe una nota y arrastrando eliges su duración. **Arrastra** una nota para
  moverla (tiempo y altura) y su **borde derecho** para cambiar la duración. **Clic derecho**
  la borra.
- **Ctrl/Mayús + arrastrar** selecciona varias. **Alt** desactiva el ajuste a la cuadrícula.
- Cuadrícula de 1/4 a 1/32 y tresillos, **Cuantizar** (Q), transponer (↑ ↓, Mayús = octava),
  mover (← →), copiar/pegar/duplicar (Ctrl+C/V/D).
- Abajo, el **carril de velocidad**: arrastra el tallo de una nota para cambiar su fuerza.
- El teclado de la izquierda suena al hacer clic. Las notas se oyen al escribirlas.
- Si una nota pasa del final del clip, el clip se alarga solo. Lo editado se oye en el
  siguiente paso del bucle, sin detener la reproducción.

**Archivos MIDI**
- *Archivo › Importar* o arrastrar un `.mid`: crea una pista por canal (el canal 10 es
  batería), respeta los cambios de tempo y, en un proyecto vacío, adopta su tempo y compás.
- *MIDI › Exportar las pistas MIDI (.mid)*. Al **exportar audio**, las pistas MIDI se
  sintetizan dentro de la mezcla.

## Mover con el teclado

- **← →** mueven los clips seleccionados: un tiempo con «Ajustar», 10 ms sin él; **Ctrl** un
  compás; **Mayús** 1 ms (alineación fina). Sin clips seleccionados, mueven el cursor.
- **↑ ↓** llevan los clips a la pista de arriba o de abajo (audio con audio, MIDI con MIDI).
  Sin clips seleccionados, cambian la pista seleccionada.
- **Alt+↑ / Alt+↓** cambian el orden de la pista seleccionada.
- **Ctrl+clic** agrega o quita clips de la selección; **Ctrl+A** los selecciona todos. Si
  arrastras uno de los seleccionados, se mueven todos juntos.
- Pulsar varias veces seguidas una flecha se deshace de una sola vez con Ctrl+Z.

## Presets de edición

- El botón **Presets** (y el menú del clip con clic derecho) aplica una combinación lista a
  todos los clips de audio seleccionados: *Voz clara*, *Podcast / locución*, *Voz cálida*,
  *Guitarra acústica*, *Bajo con cuerpo*, *Batería con pegada*, *Quitar retumbe*,
  *Teléfono / radio vieja*, *Fundido suave* y *Sin efectos*.
- En **Efectos** se elige un preset como punto de partida, se retoca y se puede **guardar
  como preset propio** (con o sin fundidos). Los propios aparecen primero (★).
- Los presets solo cambian ganancia, ecualizador, compresor y, si lo indican, fundidos: el
  archivo original no se toca y todo se puede deshacer.

## Fase 3: edición y exportación

- Importar archivos de audio que FFmpeg pueda decodificar. Se convierten a WAV a la frecuencia
  del proyecto y se conserva el archivo original.
- Clips: mover, recortar desde los bordes, dividir (S), duplicar, cortar/copiar/pegar,
  silenciar, fundidos, y 50 pasos de deshacer/rehacer.
- Efectos por clip, sin destruir el original: amplificar, invertir polaridad, ecualizador de
  3 bandas, compresor y normalizar a −1 dBFS.
- Selección temporal (Mayús + arrastrar en la regla), bucle (L) y exportación de la mezcla
  o de la selección a WAV (16/24/32 bits), MP3, FLAC u OGG, con protección contra saturación.

## Fase 2: qué hace

**Proyectos**
- Cada proyecto es una carpeta con su archivo `.onda` y una subcarpeta `Audio`.
  Se guarda solo y se vuelve a abrir el último al iniciar la app.
- Si la app se cierra de golpe mientras graba, al abrir el proyecto la toma se repara y
  vuelve a su pista, en el punto donde empezó la grabación.

**Pistas**
- Pistas mono o estéreo, cada una con:
  - nombre y color;
  - **M** (silenciar), **S** (solo) y **●** (armar para grabar);
  - entrada del dispositivo;
  - volumen de −60 a +6 dB y paneo;
  - medidor. Con la pista armada, el medidor muestra el nivel de su entrada.
- Varias pistas armadas graban a la vez, cada una desde su entrada. Por ejemplo, con una
  interfaz de 2 entradas: voz por la 1 y guitarra por la 2.
- El paneo de las pistas mono usa potencia constante (−3 dB en el centro); el de las
  estéreo, balance.

**Mezcla en tiempo real**
- Las pistas se leen desde disco por adelantado, en un hilo aparte. El hilo de audio no
  espera nunca al disco, a la interfaz ni a ningún bloqueo.
- Los cambios de volumen, paneo, M y S se oyen al instante, sin cortes.

**Compensación automática de latencia**
- La salida es el reloj maestro. En cada bloque, el motor anota qué posición de la línea
  de tiempo va a sonar y en qué instante.
- Cada bloque grabado trae el instante en que entró al micrófono. En WASAPI es la marca
  QPC del dispositivo; en ASIO se usan las latencias que informa el driver. Con eso se
  calcula qué estaba escuchando el músico y la toma se coloca exactamente ahí.
- Si el dispositivo pierde datos, o si la entrada y la salida son aparatos distintos con
  relojes que se separan, el motor rellena o recorta automáticamente para mantener la
  toma alineada.
- **Ajuste fino de latencia (ms)** para los casos raros en que el driver informe mal su
  latencia.

**Metrónomo**
- BPM de 20 a 300 y compás 2/4, 3/4, 4/4, 5/4, 6/8, 7/8 o 12/8.
- Acento en el primer tiempo y volumen ajustable.
- El clic depende solo de la posición, así que es exacto a la muestra.
- Puede sonar siempre o solo durante el **conteo previo** (0, 1 o 2 compases). Los clics
  del conteo no quedan en la toma.

**Línea de tiempo**
- Regla con compases y tiempo, rejilla de compases y tiempos, y la onda de cada clip.
- Las tomas se dibujan mientras se graban.
- Clic para mover el cursor; se sigue el cabezal al reproducir.
- Zoom con Ctrl+rueda. Desplazamiento con Mayús+rueda, con la rueda sobre la regla o con
  la barra horizontal.
- **Importar audio o MIDI** en el cursor, también arrastrándolo a la ventana. El audio se
  copia (convertido) a la carpeta del proyecto.

### Audio de WhatsApp

Guarda la nota de voz o el adjunto en tu equipo. Para colocarlo en el proyecto, usa
**Archivo → Importar audio o MIDI** (`Ctrl+I`) o arrástralo a una pista. También puedes
agregarlo desde **Archivos** y colocarlo después.

Onda Studio reconoce el audio por su contenido, incluso si el archivo no tiene extensión.
Admite, entre otros, Opus/Ogg, WebM, AAC/M4A, MP4 con solo audio y AMR. La copia editable
se guarda como WAV dentro del proyecto.

### Atajos

| Acción | Tecla |
|---|---|
| Grabar en las pistas armadas / terminar | R |
| Reproducir / detener | Espacio |
| Metrónomo · bucle | C · L |
| Ir al inicio / al final | Inicio / Fin |
| Mover clips (o el cursor) · un compás · 1 ms | ← → · Ctrl+← → · Mayús+← → |
| Clips a la pista de arriba / abajo | ↑ ↓ |
| Subir / bajar la pista seleccionada | Alt+↑ / Alt+↓ |
| Seleccionar varios clips · todos | Ctrl+clic · Ctrl+A |
| Dividir · duplicar · silenciar · eliminar | S · Ctrl+D · M · Supr |
| Deshacer · rehacer | Ctrl+Z · Ctrl+Y |
| Agregar pista mono · MIDI | Ctrl+T · Ctrl+Mayús+T |
| Editor de notas | E o doble clic en el clip MIDI |
| Multipista / edición de onda | F12 |
| Guardar · guardar como | Ctrl+S · Ctrl+Mayús+S |
| Acercar / alejar · ver todo | + / − · F |
| Proyecto nuevo / abrir · importar · exportar | Ctrl+N / Ctrl+O · Ctrl+I · Ctrl+E |
| Todos los atajos | F1 |

## Pruebas

```powershell
dotnet test tests/OndaStudio.Tests
```

160 pruebas. Las más importantes del motor graban **en lazo**: una pista con impulsos en
posiciones conocidas suena por la salida simulada, vuelve por la entrada con latencias de
45 ms y 150 ms, y se graba en otra pista. Los impulsos grabados deben caer en la misma
muestra que los originales. Las de MIDI comprueban que una nota tocada se coloca en la
muestra que sonaba, el pedal de sostén, que no queden notas colgadas al saltar, la ida y
vuelta de archivos .mid con tempo, y que la exportación incluya las pistas MIDI. Las de buses
comparan muestra a muestra la reproducción con la exportación, prueban los envíos pre y post,
el solo a través de buses, el rechazo de ciclos, la migración de proyectos v4 a v5, que el
hilo de audio no reserve memoria, que los cambios en vivo vayan en rampa sin saltos y que
cambiar el ruteo mientras suena no corte la reproducción. Las de automatización comparan también
reproducción y exportación con nodos y fundidos cruzados, y comprueban la persistencia, el recorte y el reinicio del bucle.
Las del editor de onda cubren el corte y el pegado por muestras, la conservación de las fuentes y el análisis FFT.
Las de importación comprueban la conversión a WAV de varios formatos y de archivos sin extensión.
Las del rack comparan mezcla y exportación muestra a muestra, comprueban el perfil de ruido y la
duración de los loops, y verifican que los efectos no reserven memoria durante el procesamiento.
Las de la fase 5 comparan LUFS y True Peak con FFmpeg, importan referencias MP4, MKV y MOV,
y prueban los lotes con errores, cancelación y nombres repetidos.
Las de VST3 comprueban las colas de audio, el escaneo aislado y el guardado del estado. En Windows
x64 puedes dar una ruta a un efecto VST3 de prueba mediante `ONDA_VST_TEST_PLUGIN` para probar
también el procesamiento real y el respaldo a señal original al terminar el proceso del efecto.

Prueba opcional con tu salida real (envía silencio, no suena nada):

```powershell
$env:ONDA_HW_TESTS = "1"; dotnet test tests/OndaStudio.Tests --filter HardwareSmokeTests
```

Autoprueba de la app real con el dispositivo simulado (132 comprobaciones en Windows x64 y 138 con
`ONDA_VST_TEST_PLUGIN`). Graba una guía
con conteo previo, graba otra pista encima y mide la alineación. Después prueba la mezcla,
las ediciones y la exportación, las flechas, los presets, MIDI en vivo y grabado, el editor
de notas y los archivos .mid, el monitoreo, los buses, grupos y envíos, la automatización, los fundidos cruzados
y la edición de onda por muestra con el espectrograma y la FFT. Verifica también la ventana de
carga, la importación de una nota de voz, el rack con bypass en vivo y el procesamiento reversible
de una selección. Incluye la sincronización del video, los medidores y un lote con un archivo inválido.
Con un VST3 de prueba también abre su editor, procesa audio en el rack, reabre su estado y exporta la mezcla.
Vuelve a abrir el proyecto. No abre el micrófono ni los
teclados MIDI y no cambia tus preferencias:

```powershell
& "<carpeta de compilados>\OndaStudio.exe" --selftest "C:\ruta\de\salida"
```

## Notas

- El monitoreo por software siempre tiene algo de latencia (la de la barra de estado). Si tu
  micrófono o interfaz tiene salida de audífonos con monitoreo directo, como el Yeti, esa no
  tiene latencia: en ese caso deja apagado el botón de audífonos de la pista.
- La frecuencia del proyecto se elige antes de la primera grabación (las notas MIDI se
  guardan en muestras, así que también la fijan).
- `tools/ffmpeg.exe` y `tools/ffprobe.exe` (compilación «essentials» de gyan.dev, licencia
  GPL en `tools/LICENSE`) se copian junto a la app para importar y exportar formatos.
- Para instrumentos realistas hace falta un SoundFont General MIDI (.sf2); no viene incluido.
- Si la carpeta del proyecto tiene una ruta muy larga, los compilados van a
  `%LOCALAPPDATA%\OndaStudio.Build` para no pasar del límite de 260 caracteres de Windows.
- Preferencias y registro de errores: `%LOCALAPPDATA%\OndaStudio\`.
  Proyectos: `Música\Onda Studio\Proyectos`.
