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
| 2 | Monitoreo, buses, automatización, crossfades | En curso: bloque 1 de 5 hecho, falta probarlo a mano |
| 3 | Editor a nivel de muestra, espectrograma, FFT | Pendiente |
| 4 | Rack en tiempo real, modo dual, suite DSP | Pendiente |
| 5 | Video, lotes, LUFS / True Peak | Pendiente |
| 6 | Host VST3 x64 | Pendiente |

## Mapa del código (punto de partida)
- Interfaz: `src/OndaStudio.App/` — `MainWindow.xaml(.cs)`, `MainWindow.V2.cs` (vistas, zoom, guardado),
  `MainWindow.Editing.cs` (diálogo numérico), `ViewModels/MainViewModel*.cs` (lo nuevo en `.V2.cs`),
  `Controls/` — `TimelineRenderer`, `WaveEditorView`, `TrackHeader`, `SidePanel`, `ClipShapes`, `ValueEditor`.
- Modelo: `src/OndaStudio.Core/Project/ProjectModel.cs` (`FormatVersion` 4, extensión `.onda`).
- Edición y DSP: `Core/Editing/EditHistory.cs` (`ClipEdits`: envolvente y curvas), `Core/Editing/EffectPresets.cs`,
  `Core/Audio/ClipDsp.cs` (clip, en el lector de disco), `Core/Audio/ThreeBandEq.cs` (EQ de pista), `Core/Mixing/Mixing.cs`.
- Motor: `src/OndaStudio.Audio/Engine/AudioEngine.cs`, `EngineParts.cs` (`TrackReader`).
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
| 2 | Pistas Bus/Aux y Grupos, ruteo `Out`, envíos, sin ciclos, exportación igual | Pendiente |
| 3 | Envolventes con nodos (Volumen, Paneo, Wet/Dry) por pista y clip | Pendiente |
| 4 | Crossfades automáticos y editables al superponer clips | Pendiente |
| 5 | Cierre de fase: verificación completa, README y este archivo | Pendiente |

- [x] Monitoreo de entrada en vivo (WASAPI exclusivo / ASIO), búfer mínimo estable, latencia en ms en la barra de estado.
- [x] Efectos de pista activos en la señal monitoreada.
- [ ] Pistas Bus/Aux y Grupos: ruteo `Out`, envíos desde la pestaña `Bus`, sin ciclos; exportación igual.
- [ ] Envolventes con nodos para Volumen, Paneo y Wet/Dry, por pista y clip.
- [ ] Crossfades automáticos y editables al superponer clips (revisar `ClearRange`: hoy la toma nueva reemplaza).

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

## Fase 3 — Editor de onda y análisis
- [ ] Selección por muestra: cortar, copiar, pegar, Mix Paste, silenciar, procesar selección (no destructivo).
- [ ] Zoom hasta muestras individuales.
- [ ] Espectrograma alternable o dividido.
- [ ] Ventana flotante de analizador FFT.

## Fase 4 — Rack, modo dual y suite DSP
- [ ] Cadena de efectos en tiempo real por pista/bus y por selección; cadenas en Favoritos.
- [ ] Selector `Vista Gráfica` / `Vista Numérica Rápida`, sincronizadas.
- [ ] Ventanas no bloqueantes con Preescuchar en bucle, Bypass y medidores de entrada/salida.
- [ ] Restauración: reducción de ruido por perfil, clics/pops, De-Esser, Noise Gate.
- [ ] Espacio y modulación: Reverb, Delay (BPM), Chorus, Flanger.
- [ ] Filtros, tiempo y tono: EQ paramétrico y gráfico 10/30, filtro FFT, Pitch Shift, Time Stretch, loops a BPM.
- [ ] Gráficas Win2D: curva EQ 20 Hz–20 kHz ±24 dB con Q y espectro; curva de compresor y GR;
      perfil de ruido editable; decaimiento y repeticiones.

## Fase 5 — Video, lotes y medición
- [ ] Pista de video de referencia (MP4/MKV/MOV) con ventana flotante sincronizada.
- [ ] Procesamiento por lotes.
- [ ] LUFS (EBU R128) y True Peak en el master.

## Fase 6 — VST3
- [ ] Host VST3 x64: escaneo, carga en el rack, editor del plugin, estado en `.onda`.
- [ ] Aislamiento de errores (escaneo y ejecución sin tumbar la app).
