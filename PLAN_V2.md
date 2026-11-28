# Onda Studio 2.0 — Plan y checklist

Flujo rápido y visual tipo Cool Edit Pro / Audition, con interfaz oscura WinUI 3.

## Reglas de trabajo
1. Una fase a la vez. Al terminar: compilar, probar, actualizar este archivo y **esperar confirmación**.
2. Cada fase puede abrirse en una sesión limpia leyendo solo este archivo y los archivos que toque.
3. Respuestas de chat concisas; no volcar archivos completos.
4. Ignorar `bin/`, `obj/`, `artifacts/`, `.vs/`, `.git/`, `tools/`.

## Estado
| Fase | Contenido | Estado |
|---|---|---|
| 1 | UI Cool Edit, pistas compactas, panel lateral, F12, fundidos y ganancia sobre el clip, `.onda` | Hecha; falta probarla a mano y confirmar |
| 2 | Monitoreo, buses, automatización, crossfades | En curso: bloques 1 a 4 de 5 implementados, pendiente el cierre |
| 3 | Editor a nivel de muestra, espectrograma, FFT | Implementada y verificada con audio simulado |
| 4 | Rack en tiempo real, modo dual, suite DSP | Implementada y verificada con audio simulado |
| 5 | Video, lotes, LUFS / True Peak | Implementada y verificada con audio simulado |
| 6 | Host VST3 x64 | Implementada y verificada con un efecto real |

## Mapa del código (punto de partida)
- Interfaz: `src/OndaStudio.App/` — `MainWindow.xaml(.cs)`, `MainWindow.V2.cs` (vistas, zoom, guardado),
  `MainWindow.Editing.cs` (diálogo numérico), `ViewModels/MainViewModel*.cs` (lo nuevo en `.V2.cs`),
  `Controls/` — `TimelineRenderer`, `WaveEditorView`, `TrackHeader`, `SidePanel`, `ClipShapes`, `ValueEditor`.
- Modelo: `src/OndaStudio.Core/Project/ProjectModel.cs` (`FormatVersion` 5, extensión `.onda`), `Project/Routing.cs` (ruteo sin ciclos), `Project/AutomationData.cs` (nodos y curvas) y `Project/Crossfades.cs` (fundidos cruzados).
- Edición y DSP: `Core/Editing/EditHistory.cs` (`ClipEdits`: envolvente y curvas), `Core/Editing/EffectPresets.cs`,
  `Core/Audio/ClipDsp.cs` (clip, en el lector de disco), `Core/Audio/ThreeBandEq.cs` (EQ de pista), `Core/Mixing/Mixing.cs`.
- Motor: `src/OndaStudio.Audio/Engine/AudioEngine.cs`, `EngineParts.cs` (`TrackReader`), `MixGraph.cs` (mezcla por grafo,
  la misma en reproducción y exportación).
- Verificación: `dotnet test tests/OndaStudio.Tests` y `OndaStudio.exe --selftest <carpeta>` (`Services/SelfTest.cs`).

## Verificación al cerrar cada fase
- [ ] Compila x64 sin errores ni advertencias nuevas.
- [ ] Pruebas xUnit y autoprueba en verde, con pruebas nuevas para lo agregado.
- [ ] Revisión visual a 1920×1080 al 150 % y en ventana angosta.
- [ ] Proyectos anteriores abren sin pérdida de datos.
- [ ] README y este archivo actualizados.

---

## Fase 1 — Interfaz nueva, manipulación directa y `.onda`

**Resultado:** compila sin advertencias; 79 pruebas y 73 comprobaciones de la autoprueba en verde (línea base: 67 y 56).

**Pendiente de comprobar a mano** (la autoprueba no mueve el ratón ni usa dispositivos reales):
- [ ] Arrastrar tiradores de fundido, línea de ganancia, bordes de selección y menús de clic derecho.
- [ ] Doble clic para teclear valores.
- [ ] Arrastrar desde Archivos, Efectos y Favoritos a una pista.
- [ ] Auto-Play (usa el dispositivo predeterminado de Windows, no el elegido en la app).
- [ ] Ventana angosta (mínimo 1040 px) y selector de «Guardar como».
- [ ] EQ de pista a oído con la tarjeta real.

**Decisiones y límites:**
- La barra de transporte quedó en `MainWindow.xaml` (no como control aparte).
- Fundido sobre una selección interior: parte el clip en sus bordes (no destructivo, se deshace).
- Deshacer puede revertir cambios hechos a una pista antes de bloquearla.
- En la vista de edición, Supr, flechas y Ctrl+X no actúan hasta la Fase 3.

### 1.0 Línea base
- [x] Compilar y correr pruebas y autoprueba antes de tocar nada; anotar el resultado.

### 1.1 Proyecto `.onda` (primero: lo demás depende del modelo)
- [x] Guardar como `.onda` (misma carpeta + `Audio/`); seguir abriendo `.ondaproj` y conservar el original.
- [x] `FormatVersion` 4: curva de entrada/salida por clip, `Locked` y EQ H/M/L por pista, lista de archivos del proyecto.
- [x] Diálogo abrir, arrastrar y soltar, "guardar como" y reapertura del último proyecto.

### 1.2 Fundidos y ganancia (lógica en Core)
- [x] Curvas Lineal, Logarítmica, Exponencial y S en `ClipEdits.Envelope`; respetar clips partidos (`EnvelopeOffset`).
- [x] Misma curva en reproducción, exportación y dibujo; pruebas unitarias.

### 1.3 Layout y barra de transporte
- [x] Separar `MainWindow.xaml` en controles: `TransportBar`, `SidePanel`, `TrackHeader`, `WaveEditorView`.
- [x] Barra compacta: Inicio, Stop, Play, Pausa, Bucle, Grabar; zoom H/V, a selección, ver todo; reloj grande.
- [x] Medidores Master L/R con pico; LUFS y True Peak muestran "—" hasta la Fase 5.
- [x] Conservar tempo, metrónomo, ajustes de grabación y audio, y menú.
- [x] Zoom vertical y zoom a selección en `TimelineRenderer`.

### 1.4 Pistas compactas
- [x] Altura ~80 px (hoy el mínimo es 172) para ver 6–8 pistas; ajustable.
- [x] Siempre visibles: nombre, R, S, M, monitoreo (deshabilitado hasta Fase 2), FX, Lock.
- [x] Pestañas `Vol` (dB, paneo, Rec; Out fijo en Master hasta Fase 2), `EQ` (H/M/L), `Bus` (aviso hasta Fase 2).
- [x] EQ de pista funcional en el motor y en la exportación, sin clics al mover.
- [x] Lock: impide mover, recortar, editar, borrar y grabar sobre la pista.
- [x] FX (hasta Fase 4): abre el editor numérico actual para los clips de la pista.

### 1.5 Panel lateral colapsable
- [x] `Archivos`: audio/MIDI/video, filtros, Auto-Play (preescucha sin mover el cursor), arrastrar a una pista.
- [x] `Efectos`: árbol por categorías; aplicar/arrastrar los que ya existen, el resto atenuados.
- [x] `Favoritos`: presets actuales (integrados y propios); cadenas en Fase 4.

### 1.6 Vistas y F12
- [x] Conmutador Multipista / Edición de Onda arriba a la izquierda + F12.
- [x] Doble clic en clip de audio → Edición de Onda; en clip MIDI → piano roll como hoy.
- [x] Edición de Onda básica: onda grande del clip, zoom de precisión, selección con bordes arrastrables,
      fundidos y ganancia. (Cortar/pegar por muestra es Fase 3.)

### 1.7 Manipulación directa
- [x] Tiradores de fundido en las esquinas superiores, con curva en vivo; clic derecho elige la forma.
- [x] En el editor, fundidos sobre la selección.
- [x] Línea de ganancia arrastrable (−60 a +24 dB): la onda crece o encoge, tooltip en dB, aviso de saturación.
- [x] Doble clic en un valor para teclearlo; un arrastre = un paso de deshacer.
- [x] El diálogo numérico actual se conserva y queda sincronizado (incluye forma de curva).

**Hecho cuando:** se ven 6+ pistas, F12 alterna vistas, fundidos y ganancia se editan con el mouse y se oyen igual
que se ven, y un proyecto antiguo se abre y se guarda como `.onda`.

---

## Fase 2 — Monitoreo, buses, automatización, crossfades

Un bloque por sesión. Los cambios de modelo de los bloques 2–4 usan `FormatVersion` 5 con campos opcionales.

| Bloque | Contenido | Estado |
|---|---|---|
| 1 | Monitoreo de entrada, búfer mínimo estable, latencia en la barra de estado | Hecho; falta probarlo a mano |
| 2 | Pistas Bus/Aux y Grupos, ruteo `Out`, envíos, sin ciclos, exportación igual | Hecho; falta probarlo a mano |
| 3 | Envolventes con nodos (Volumen, Paneo, Wet/Dry) por pista y clip de audio | Hecho; falta probarlo a mano |
| 4 | Crossfades automáticos y editables al superponer clips | Implementado, con verificación manual parcial |
| 5 | Cierre de fase: verificación completa, README y este archivo | Pendiente |

- [x] Monitoreo de entrada en vivo (WASAPI exclusivo / ASIO), búfer mínimo estable, latencia en ms en la barra de estado.
- [x] Efectos de pista activos en la señal monitoreada.
- [x] Pistas Bus/Aux y Grupos: ruteo `Out`, envíos desde la pestaña `Bus`, sin ciclos; exportación igual.
- [x] Envolventes con nodos para Volumen, Paneo y Wet/Dry, por pista y clip de audio.
- [x] Crossfades automáticos y editables al superponer clips de audio durante la edición.

### 2.1 Monitoreo (hecho)

**Resultado:** compila sin advertencias; 93 pruebas (+14) y 82 comprobaciones de la autoprueba (+9) en verde.

**Código:** `Audio/Engine/InputMonitor.cs` (anillo entrada → salida con colchón y corrección de deriva),
`AudioEngine` (`PrepareMonitor`, `RenderIdleMonitor`, `MonitorLatencyMs`, `OutputGlitches`),
`ISameCycleInput` en `Input/IAudioInput.cs` (ASIO entrega la entrada antes de la salida),
`CallbackWatch` en `Output/IAudioOutput.cs` (cortes de salida), `Audio/BufferTuner.cs` (búfer automático),
`TrackMix.Monitor`/`Input`, `TrackData.Monitor` (`[JsonIgnore]`), `ViewModels/MainViewModel.Monitoring.cs`,
botón de audífonos en `TrackHeader`, latencia en la barra de estado. Pruebas: `tests/.../V2Phase2Tests.cs`,
`Services/SelfTest.V2Phase2.cs`.

**Pendiente de comprobar a mano:**
- [ ] Monitorear con audífonos en WASAPI compartido, exclusivo y ASIO: sin clics, y la latencia de la barra coincide con lo que se oye.
- [ ] EQ, volumen, paneo, M y S de la pista cambian lo monitoreado; grabar con monitoreo encendido.
- [ ] Búfer «Automático»: arranca al mínimo y, si hay cortes, sube solo (mensaje en la barra de estado).
- [ ] El botón Audio de la barra muestra sistema, dispositivos, búfer, grabación y MIDI.

**Decisiones y límites:**
- El monitoreo es manual (botón por pista), no automático al armar. No se guarda en el proyecto (evita acople al abrir).
- Se permite monitorear una pista bloqueada (escuchar no cambia nada). Las pistas MIDI no lo usan: ya suenan con el teclado.
- Hasta la Fase 4, «efectos de pista» son EQ, volumen y paneo; los efectos de clip no aplican a la entrada.
- En ASIO la monitorización es del mismo ciclo; la grabación sigue recibiendo la entrada después de la salida, así que su alineación no cambió.
- Búfer automático: solo en WASAPI (en ASIO el búfer lo fija el driver). Sube con 3 cortes en 10 s y espera a que se detenga
  la reproducción para reabrir el audio. Cortes detectados: en exclusivo y ASIO por el ritmo de las llamadas del driver; en compartido
  cuando Windows se queda sin datos pendientes.
- Corregido de la Fase 1: el botón Audio de la barra mostraba por error el panel de «Selección»; ahora tiene sistema de audio,
  dispositivos, búfer, panel ASIO, latencia, grabación (calidad, frecuencia, límite, ajuste fino) y MIDI.

### 2.2 Buses y grupos (hecho)

**Resultado:** compila sin advertencias; 106 pruebas (+13) y 94 comprobaciones de la autoprueba (+12) en verde
(tres autopruebas seguidas sin fallos después de la revisión).

**Código:**
- Modelo (`FormatVersion` 5, campos opcionales): `TrackData.Kind` (`Normal`, `Bus`, `Group`), `Output` (id del bus o grupo;
  null = Master) y `Sends` (`SendData`: `Target`, `LevelDb`, `PreFader`). `Kind` y `Output` no se escriben si valen lo de
  siempre. `Core/Project/Routing.cs`: `CanSetOutput`, `CanSend`, `WouldCycle`, listas de destinos válidos, `Disconnect` y
  `Sanitize` (al abrir descarta destinos que no existen, que no son buses, envíos repetidos y lo que cierre un ciclo).
- Motor: `Audio/Engine/MixGraph.cs`. Orden topológico, búferes de cada bus reservados al construirlo (en `RebuildTracks`,
  fuera del hilo de audio) y tramos de hasta 4096 frames. Por pista: señal → EQ → paneo (punto pre-fader) → volumen
  (post-fader) → salida; los envíos toman el punto que toque. El monitoreo del Bloque 1 entra por el mismo grafo
  (`IMixSource.Fill` en `AudioEngine`), parado o reproduciendo. El grafo vuelve a comprobar los ciclos: un dato raro no
  cuelga el hilo de audio.
- Exportación: `AudioFiles.RenderMix` usa el mismo `MixGraph` con lectura directa del disco (`OfflineSource`).
- Interfaz: `Controls/TrackHeader` («Out» con combo; pestaña Bus con bus, On, Pre, nivel y «+ Bus»; los buses ocultan
  R, monitoreo y FX y muestran qué les llega), `ViewModels/TrackViewModel` (estado de ruteo y niveles en vivo),
  `ViewModels/MainViewModel.Routing.cs` (`AddBus`, `SetOutput`, `SetSend`, `SetSendPreFader`), menú Pistas y «+ Pista».
- Pruebas: `tests/.../V2Phase2BusTests.cs`, `Services/SelfTest.V2Buses.cs` (capturas 18–20).

**Pendiente de comprobar a mano:**
- [ ] Crear bus y grupo desde el menú Pistas y desde «+ Pista»; el grupo nuevo se lleva la pista seleccionada.
- [ ] Cambiar «Out» con el combo y comprobar que no ofrece destinos que cierren un ciclo.
- [ ] Envíos: On, Pre, nivel con el deslizador y con doble clic; oír que post sigue al volumen y pre no.
- [ ] Solo y mute de pistas dentro de un grupo y de un bus; solo del grupo; F12 con «solo» del editor.
- [ ] Cambiar «Out», envíos, Pre y crear o borrar buses mientras suena: el transporte sigue sin corte.
- [ ] Mover volumen, paneo y nivel de envío, y pulsar M o S mientras suena: sin chasquidos.
- [ ] Eliminar un bus con pistas que salen o envían a él y deshacer con Ctrl+Z.
- [ ] Exportar un proyecto con buses y compararlo a oído con la reproducción.
- [ ] Abrir un proyecto v4 real, guardarlo y volver a abrirlo.
- [ ] Pestaña Bus a 150 % y en ventana angosta.

**Decisiones y límites:**
- Bus y grupo son el mismo nodo en el motor (estéreo, sin clips, con EQ, volumen, paneo, M y S). Diferencia de uso:
  los envíos solo van a buses auxiliares; el «Out» puede ir a un bus o a un grupo. Un bus puede salir a otro bus.
- Pre-fader = después del EQ y el paneo, antes del volumen. Un envío nuevo empieza post-fader a 0 dB.
- Una pista silenciada (o apagada por el solo de otra) no suena ni envía, tampoco pre-fader.
- Solo: una pista en solo hace sonar los buses y grupos a los que llega (por «Out» o envío). Un bus o grupo en solo hace
  sonar las pistas que le llegan por «Out» (no las que solo le envían).
- Las notas MIDI tocadas en vivo con el transporte parado ahora respetan el solo, como al reproducir (antes solo el mute).
- «Out», activar o quitar un envío y pre/post van al historial (Ctrl+Z). El nivel de envío es en vivo, como el volumen,
  y deshacer lo conserva.
- Cambiar el ruteo (salida, envíos, pre/post, crear o borrar un bus o grupo) no detiene el transporte: el motor arma un
  grafo nuevo y las pistas siguen leyendo donde iban (`AudioEngine.TryUpdateRouting`). Deshacer y las demás ediciones
  siguen reconstruyendo el motor. Quitar un bus que sonaba lo corta de golpe.
- Eliminar un bus: lo que salía a él vuelve a Master y sus envíos se quitan, en el mismo paso de deshacer.
- Buses y grupos no graban, no monitorean ni llevan clips: no aceptan clips movidos ni pegados, y soltar un archivo sobre
  ellos crea una pista nueva.
- Las pistas se procesan en el orden del grafo, no en el de pantalla. Sin plugins todavía no hay latencia que compensar
  entre caminos (hasta la Fase 4/6).

**Ajustes tras la revisión (antes del Bloque 3):**
- Rampas en `MixGraph`: volumen, paneo, mute/solo y nivel de envío siguen al valor pedido con una constante de 5 ms
  (99 % en ~23 ms), por muestra y sin reservar memoria. El estado vive en `TrackPlayback.Smooth` y `SendMix.Smoothed`,
  así sobrevive al cambio de grafo. La primera vez (y al exportar) se toma el valor tal cual: la exportación sigue igual
  a la reproducción. Un envío nuevo en una pista que ya sonaba entra desde cero. Base para la automatización.
- Ruteo en caliente: `SyncEngineTracks(routingOnly: true)` en `CommitRouting`, `AddBus` y al borrar un bus.
- Autoprueba: la medición de picos de `SelfTest.V2Buses` competía con la interfaz, que vacía los medidores en cada
  fotograma, y a veces leía 0 (fallaba también sin estos cambios). Ahora lee seguido y se queda con el máximo.
- Pendiente de decidir: si «Grupo» debe ser un submix (como ahora) o pistas vinculadas (fader, M, S, selección);
  si una pista silenciada debe seguir mandando sus envíos pre-fader, y si el punto pre-fader va antes del paneo.

### 2.3 Automatización (hecho)

**Resultado:** compilación Release x64 sin advertencias, 114 pruebas xUnit (+8) y 98 comprobaciones de la autoprueba (+4) en verde.

- Desde el menú contextual de Multipista o los menús Pistas y Editar se elige Volumen, Paneo o Wet/Dry.
  Se muestra una curva a la vez. Clic añade un nodo, arrastrar lo mueve y clic derecho permite teclear
  su valor, eliminarlo o quitar la curva. Esc cierra la edición. Cada gesto confirmado se guarda y se puede
  deshacer. Confirmar un cambio detiene el transporte, como las demás ediciones de clips.
- El formato 5 guarda las curvas como campos opcionales. La pista usa frames del proyecto. El clip de audio
  usa frames de su archivo para conservar la curva al mover, dividir o recortar. Los nodos se interpolan
  linealmente y el primero y el último mantienen su valor en los extremos.
- En pistas de audio y MIDI, buses y grupos, la curva de volumen o paneo toma el lugar del ajuste fijo.
  En clips de audio, el volumen automatizado se suma a la ganancia fija en dB y el paneo se aplica al clip
  antes de sumar la pista. Wet/Dry mezcla la señal original con el EQ de pista o con el EQ y compresor
  del clip. La polaridad, la ganancia y los fundidos del clip se aplican a ambas señales.
- `ClipDsp` y `TrackReader` aplican las curvas del clip. `MixGraph` aplica las de pista según la posición
  exacta del transporte en reproducción y exportación. Las pruebas cubren la persistencia, el recorte,
  el paneo mono, la equivalencia con la exportación, el límite del bucle y las reservas del hilo de audio.

**Verificación en la app:**
- [x] Abrir la curva de paneo de un clip desde Editar, añadir y mover un nodo y cerrar con Esc en la app con el dispositivo simulado.
- [x] Teclear un paneo de 25 % en un nodo y verificar que el archivo `.onda` guarda el valor exacto.
- [ ] Probar la eliminación de nodos y revisar el carril al 150 % y en ventana angosta.
- [ ] Escuchar volumen, paneo y Wet/Dry en una pista, un bus y un clip de audio, y comparar con el WAV.
- [ ] Investigar en el cierre de fase los avisos intermitentes de guardado de la autoprueba. Windows notificó
  fallos en `File.Replace` en algunos intentos; el valor exacto verificado quedó guardado.

### 2.4 Fundidos cruzados (hecho)

- La compilación Release x64 quedó sin advertencias. Pasaron 124 pruebas xUnit (+10) y 103 comprobaciones de la
  autoprueba (+5), incluidos los casos de mezcla por muestras, persistencia y reemplazo de tomas.
- Al mover, pegar o colocar clips de audio se crea un fundido cuando el final de un clip se superpone con el inicio
  del siguiente en una misma pista. Los solapes existentes conservan su mezcla al abrirse y pueden activarse con
  clic derecho. Los solapes con un clip contenido por completo, con bordes iguales o con un tercer clip usan suma.
- La franja violeta de la línea de tiempo muestra ambas curvas. El tirador ajusta la duración. El menú permite
  elegir la forma, teclear la duración en ms, usar todo el solape o desactivar el fundido. El ajuste y la colocación
  del clip se pueden deshacer.
- El clip que sale baja en la misma proporción en que sube el que entra. Si se
  acorta el fundido, queda centrado y antes y después se oye un solo clip. Silenciar un clip o abrir un proyecto
  con su archivo ausente deja audible al otro durante el solape.
- Los ajustes se guardan por pareja en campos opcionales del formato 5. `TrackReader` usa la misma curva en
  reproducción y exportación, junto con las automatizaciones y los efectos de cada clip. `ClearRange` sigue
  reemplazando el tramo al regrabar o recuperar una toma. Si el reemplazo parte un clip antes de un fundido,
  el ajuste queda en el fragmento que aún se superpone.

**Verificación en la app**

- [x] Arrastrar un clip sobre otro, ajustar el tirador y verificar que una duración de 180 ms quedó guardada en el `.onda`.
- [ ] Comprobar el menú en ventana angosta y en la revisión de diseño al 150 %.
- [ ] Escuchar y exportar un empalme en el equipo real, y comprobar que una toma nueva sigue reemplazando la anterior.

## Fase 3 — Editor de onda y análisis

- [x] Selección por muestra, cortar, copiar, pegar, Pegar mezcla, silenciar y procesar con efectos y normalización.
- [x] Zoom hasta muestras individuales, con puntos para las muestras y regla de frames al acercar.
- [x] Espectrograma como vista completa o dividido con la onda, alineado con la regla.
- [x] Ventana flotante de analizador FFT con tamaño seleccionable y lectura en Hz y dBFS.

El corte cierra el hueco dentro del tramo abierto. Pegar inserta en el cursor o reemplaza la selección.
Pegar mezcla suma el portapapeles desde el cursor o desde el inicio de la selección y guarda un WAV derivado
de 32 bits flotante en los canales de la pista. Los archivos de origen se conservan. El historial permite
deshacer y rehacer los cambios. Si se corta todo el tramo, se puede pegar desde Multipista.

`WaveEdits` usa intervalos de frames con extremo final excluido. `ClipData.WaveGroup` es un campo opcional
del formato 5 que permite reabrir juntos los fragmentos contiguos de una edición. `WaveRegionReader`
lee los efectos de los clips para Pegar mezcla y el análisis. El espectrograma se calcula fuera del hilo de
la interfaz. La ventana FFT sigue el cursor al detenerse y el cabezal durante la reproducción.

La compilación Release x64 quedó sin advertencias. Pasaron 129 pruebas xUnit y 113 comprobaciones de la
autoprueba. Se verificaron una selección de una muestra, el pegado de mezcla con los WAV originales intactos
y la reapertura de los fragmentos en formato 5. Se revisó la vista dividida en ventana maximizada y angosta,
el zoom muestra a muestra y la lectura de un tono de 1,500 Hz en el analizador flotante.

## Fase 4 — Rack, modo dual y suite DSP
- [x] Cadena de efectos en tiempo real por pista/bus y preescucha por selección. Cadenas en Favoritos.
- [x] Selector `Vista gráfica` / `Vista numérica rápida`, sincronizadas.
- [x] Ventana no bloqueante con Preescuchar en bucle, Bypass y medidores de entrada/salida.
- [x] Restauración con perfil de ruido, eliminación de clics y pops, De-Esser y puerta de ruido.
- [x] Espacio y modulación con Reverb, Delay al BPM, Chorus y Flanger.
- [x] EQ paramétrico y gráfico de 10/30 bandas, Filtro FFT, Pitch Shift, Time Stretch y ajuste de loops al BPM.
- [x] Gráficas Win2D de EQ de 20 Hz a 20 kHz (±24 dB) con Q y espectro, curva y reducción del compresor,
      perfil de ruido editable, decaimiento de reverb y repeticiones de delay.

El rack entra después del EQ de pista y antes del paneo y los envíos. El grafo procesa la misma cadena
durante la reproducción y la exportación. El campo opcional `TrackData.Rack` se guarda en el formato 5.
Las cadenas de Favoritos se guardan en las preferencias del equipo.

La ventana se abre con **FX** o desde **Efectos** y **Favoritos**. El rack del editor procesa el tramo
activo y guarda un WAV nuevo con deshacer. Time Stretch y el ajuste al BPM se aplican a una selección
y preescuchan el resultado renderizado en la salida predeterminada de Windows. En tiempo real, la
latencia de los efectos espectrales y de tono puede desfasar rutas paralelas.

La compilación Release x64 quedó sin advertencias. Pasaron 145 pruebas xUnit y 124 comprobaciones de
la autoprueba. La reproducción y la exportación coincidieron muestra a muestra con racks en una
pista y un bus. Se comprobó la reapertura de la cadena en un proyecto y se revisaron ambas vistas a
1920×1080 con escala del 150 %, incluida una ventana de rack de 828 px de ancho.

## Fase 5 — Video, lotes y medición
- [x] Pista de video de referencia (MP4/MKV/MOV) con ventana flotante sincronizada.
- [x] Procesamiento por lotes.
- [x] LUFS (EBU R128) y True Peak en el máster.

La referencia tiene un carril propio y un inicio editable en muestras. El proyecto guarda una copia
H.264 silenciosa de 30 fps y hasta 1280×720. El visor sigue el reloj audible, el cursor y los saltos
del bucle. El original queda disponible en Archivos y **Guardar como** copia el video auxiliar.

El lote produce WAV, MP3, FLAC u Ogg con frecuencia seleccionable. Puede aplicar una cadena de
Favoritos, ajustar LUFS y atenuar a −1 dBTP antes de codificar. Los errores se informan por archivo,
los nombres repetidos reciben un sufijo y la cancelación conserva las salidas publicadas.

El máster mide sonoridad integrada con compuertas, sonoridad de 400 ms y 3 s y pico real interpolado.
Se analiza la mezcla antes del metrónomo. Las barras reinician la medición.
[ITU-R BS.1770-5](https://www.itu.int/rec/R-REC-BS.1770-5-202311-I) · [EBU R 128](https://tech.ebu.ch/publications/r128)

La compilación Release x64 quedó sin advertencias. Pasaron 156 pruebas xUnit y 131 comprobaciones
de la aplicación. Se compararon LUFS y pico real con FFmpeg a 44,1, 48 y 96 kHz. Se validó el
video en pausa y en bucle, el guardado con un bloqueo temporal y un lote con un archivo inválido.
Se revisaron el visor, el máster y la ventana angosta de lotes a 1920×1080 con escala del 150 %.

## Fase 6 — VST3
- [x] Host de efectos VST3 x64 con escaneo, carga en el rack, editor del plugin y estado en `.onda`.
- [x] Aislamiento del escaneo y del procesamiento en procesos separados.

El catálogo local se llena desde el selector del rack. Onda Studio inicia un proceso de escaneo
por módulo y un proceso independiente por instancia activa. El callback intercambia bloques mediante
dos colas en memoria compartida. Si falta un bloque, usa la señal original con el mismo búfer.
**Reintentar** vuelve a abrir el efecto con el último estado guardado.

El rack admite la entrada y salida principales de efectos mono o estéreo del módulo VST3 x64.
**Guardar estado**, **Guardar** y **Guardar como** capturan el estado del plugin. La exportación
procesa los efectos activos en procesos propios y responde con un error si falla alguno.
El puente en vivo añade 1024 muestras por instancia, que pueden desfasar rutas paralelas.
[Vst3HostSharp](https://www.nuget.org/packages/Vst3HostSharp/1.0.568-r)

La compilación Release x64 quedó sin advertencias. Pasaron 160 pruebas xUnit y 138 comprobaciones
de la aplicación. Con Surge XT Effects se verificaron el procesamiento en vivo, la ventana del
plugin, el estado al reabrir el proyecto y la exportación WAV. Al terminar su proceso durante la
prueba, el rack conservó la señal original. Se revisó el rack angosto a escala del 150 %.
[Surge XT](https://github.com/surge-synthesizer/surge)
