# Guitar Pro Gamer

[English documentation](README.md) · [Descargar la última versión](https://github.com/wencesbc/guitar-pro-gamer/releases/latest)

La aplicación se inicia en inglés. Selecciona **Settings → Language → Español** para cambiar de idioma. La aplicación recuerda tu elección.

Ampli de guitarra + visor + juego para aprender canciones de Guitar Pro con tu guitarra de verdad (enchufada a la interfaz de audio):
las notas y los acordes bajan por un mástil de neón hacia el plano de golpeo, la app escucha tu guitarra (detección de nota / acorde) y te puntúa.

* Modos: *Escuchar y mirar*, *Aprender* (espera a que toques) y *Reto* (puntúa tiempo y afinación, estrellas, XP y niveles).
* Ampli con presets, afinador guiado, entrenador de cambios de acordes, espectrograma, repetición de compases, velocidad y audio de fondo en canciones convertidas.
* Idiomas: inglés y español (en Ajustes).

En Windows de 64 bits puedes cambiar **Controlador de audio** a **ASIO** en **Ajustes** para usar ASIO full-duplex de baja latencia (selección de canales de entrada y salida, ampli DSP en C# en tiempo real, puente para metrónomo/acompañamiento y panel de control nativo). En Linux con PipeWire/JACK puedes cambiar **Controlador de audio** a **JACK / PipeWire (baja latencia)** para audio full-duplex en tiempo real con tamaño de búfer y frecuencia configurables (`32–1024` muestras, `44,1–192 kHz`) sin los búferes de PulseAudio/Godot. En macOS, elige **CoreAudio (baja latencia)** para seleccionar el canal de entrada y configurar el búfer y la frecuencia de muestreo. Si usas dispositivos distintos, el juego adapta la señal de la guitarra a la frecuencia de salida. En **Ampli y sonidos** también puedes encadenar plugins **VST3** (y AudioUnit en macOS) externos de efectos o simuladores de ampli, con opción **Saltar ampli base** para señal limpia (DI), ventanas nativas del plugin, reordenado/bypass individual y guardado automático de estado por preset.

Al seleccionar un preset se recupera su cadena de plugins. Los presets sin plugins vacían la cadena y activan el ampli integrado. Si falta la biblioteca nativa, el ampli integrado sigue disponible. Para arrancar sin cargar plugins, usa `GPG_DISABLE_VST=1`. Se conservan los ajustes guardados.

## Cómo importar canciones

Si tienes un ZIP, descomprímelo primero. Para probar una canción, arrastra un archivo de Guitar Pro a la ventana. La aplicación lo copia en la biblioteca y lo abre.

### Guitar Pro y canciones convertidas

1. Abre **Biblioteca → + Añadir canciones**.
2. Elige **Añadir archivos…** para seleccionar uno o varios archivos `.gp3`, `.gp4`, `.gp5`, `.gpx`, `.gp` o `.rsong`. Para importar toda la colección, elige **Añadir carpeta** y selecciona la carpeta que descomprimiste. La aplicación también busca en las subcarpetas.
3. Busca la canción por título o artista. Elige una pista o deja **Auto** y pulsa **Escuchar**, **Aprender** o **Tocar**.

Conserva cada canción convertida en su propia carpeta junto con el audio, la portada y los metadatos. Selecciona `song.rsong` para copiar el paquete completo. Los paquetes antiguos siguen funcionando.

### Paquetes de Rocksmith (.psarc)

1. Abre **Biblioteca → + Añadir canciones → Importar canciones .psarc** y pulsa **+ Añadir archivos**. Para una carpeta completa, usa **Biblioteca → Gestionar → Convertir una carpeta…** o arrástrala a la ventana. Arrastrar una carpeta siempre abre el conversor de Rocksmith.
2. Marca **Convertir también el audio** para incluir el acompañamiento. El audio Wwise Vorbis `.wem` se reempaqueta directamente a `.ogg` con el decodificador C# integrado (`Ww2Ogg.Core`) sin necesidad de binarios externos. `vgmstream-cli` y `ffmpeg` solo se usan como respaldo opcional para archivos `.wem` que no sean Vorbis (se buscan de forma nativa en `PATH`, la carpeta de la app y, en Windows, `WinGet\Links`). Puedes convertir solo las notas desactivando la casilla.
3. Pulsa **▶ Convertir**, espera a que termine la cola y vuelve a **Biblioteca → Filtros → Jugables** para encontrar la canción.

El conversor admite paquetes de una canción con arreglos de guitarra o bajo en XML o SNG. No admite archivos con varias canciones como `songs.psarc`. **Filtros → Sin convertir** muestra los paquetes de la carpeta de canciones y, en Linux, los de la carpeta de DLC de Steam.

### Si la canción no aparece

Borra la búsqueda y los filtros, pulsa **Biblioteca → Gestionar → Volver a buscar** y cierra el diálogo. Si ocultaste la canción, pulsa **Mostrar canciones ocultas**. **Abrir carpeta** muestra dónde se guardan las copias. Por defecto es `GuitarProGamer/songs` dentro de tu carpeta de música. Puedes elegir otra ubicación con **Cambiar carpeta…**. La importación conserva los archivos originales.

## Arranque

Necesitas Godot 4.7.2 con soporte para **.NET** (`godot-mono`), el SDK de .NET (10) y PulseAudio / PipeWire.

```
dotnet build                      # o abre GuitarProGamer.sln en Rider y compila
godot-mono --path .               # o abre el proyecto en el editor de Godot
```

> **Nota Arch/CachyOS:** si `dotnet build` falla con *“Workload set version … has missing manifests”* (instalación de workloads
> del sistema rota, no tiene que ver con este proyecto) ejecuta `sudo dotnet workload repair`, o compila con
> `MSBuildEnableWorkloadResolver=false dotnet build` (la misma variable sirve al lanzar Rider / Godot).
> El proyecto añade los paquetes locales de Godot si existe el directorio del paquete de Arch.

## Publicaciones de escritorio

[Desktop release](.github/workflows/desktop-release.yml) ejecuta las siete suites automáticas y empaqueta Linux x64, Windows x64 y macOS universal en cada PR a `master`. Al actualizar `master`, repite las comprobaciones y publica las tres descargas con las sumas SHA256 y las notas de cambios. Las PR no publican versiones.

Durante siete días puedes descargar el ZIP universal para macOS de cada PR en **Actions → Desktop release → Artifacts**. La prueba en macOS comprueba ambas arquitecturas del ejecutable, abre la aplicación exportada, carga CoreAudio y ejecuta las simulaciones de audio. Para probar una interfaz física, toca primero con el mismo dispositivo de entrada y salida y después con una entrada USB y los altavoces integrados.

Cada publicación incrementa el último número de la etiqueta estable más reciente `vX.Y.Z`. El proceso actualiza las versiones de Godot y .NET en una copia temporal. Si el commit ya está publicado, se omite la publicación. Para reintentar una compilación fallida, elige **Actions → Desktop release → Run workflow** en `master`.

En Linux con .NET 10, Git, curl, zip y unzip, ejecuta `ci/desktop.sh v0.1.2` para probar y empaquetar el último commit local. Descarga el editor y las plantillas de Godot y guarda los resultados en `bin/releases/v0.1.2/`. Puedes definir `GODOT_CACHE` con una ruta absoluta para reutilizar las descargas verificadas.

## Menú y biblioteca

El menú ofrece una primera lección de cuerdas al aire o permite retomar la última sesión.

**Modo libre**, en el menú principal, no necesita canción ni puntúa. Muestra la nota que tocas, los cents de desviación y su sitio en el mástil, con la afinación elegida en **Ajustes**. Reconoce notas sueltas, no acordes. Una misma nota puede tocarse en varios sitios, así que la posición mostrada es la más probable. Pulsa `Esc` para volver.
En la biblioteca, **Para empezar** muestra versiones sin acordes, hasta el traste 5 y con un máximo de 100 notas por minuto de media. Puedes buscar por canción o artista sin tildes y escribir «acdc» para encontrar «AC/DC».

Elige **Mi nivel** para que el juego seleccione una versión. El desplegable **Auto** permite elegir otra pista y recuerda tu elección para esa canción y nivel. Los filtros y la dificultad se aplican a la versión que tocarás. Las estrellas indican tu progreso.

Al seleccionar una canción con grabación, oirás el audio sin salir de la biblioteca. Puedes pararlo con el botón **Parar** o con `Esc`.

Pulsa **Vista previa** para escuchar la grabación sincronizada con el mástil en miniatura al 100 % de velocidad. Si no hay grabación, oirás las notas guía de la pista elegida. Puedes pausar, arrastrar la barra o abrir **Compás** para saltar a una sección. Pulsa **Cerrar** o `Esc` para volver a la ficha sin alterar la partida.

La ficha muestra la afinación y los trastes o diagramas de acordes. En **Aprender**, el modo inicial, la canción espera a que toques cada nota. **Tocar** inicia **Reto**, que sigue el ritmo y puntúa. **Escuchar** reproduce la canción sin puntuar. El menú **•••** reúne la edición y la gestión del archivo.

Ocultar una canción conserva el archivo. Enviar a la papelera solo afecta al archivo `.rsong` seleccionado.

## Controles

* `Espacio` o `Pausa` para tocar o pausar · `Esc` menú de pausa · `Ctrl+F` buscar canciones.
* Al tocar se ocultan los controles. Pulsa una de esas teclas o haz clic para pausar y volver a verlos.
* Arrastra arriba/abajo sobre el mástil para moverte por la canción · rueda = un pulso · `Ctrl` + rueda = separación de las notas.
* Barra de compases (arriba): clic = saltar, arrastrar = elegir un bloque a repetir, doble clic = quitarlo.

## Estructura del código (`src/`)

| Carpeta | Contenido |
|---|---|
| `Core/` | `Cfg` (ajustes y progreso en JSON), `I18n` / `I18nEs` (traducciones y formateador tipo printf) |
| `Songs/` | modelo de canción, lectores de Guitar Pro (`GpBinary`, `GpifReader`), `TrackBuilder`, acordes, catálogo, `.rsong` |
| `Audio/` | `AudioEngine` (cadena del ampli en buses de Godot), `AmpDsp` / `VstRack` (rack multi-plugin VST3 / AudioUnit con `OwnAudioVst`), `AsioSamples` / `AsioNative` / `AsioSession` (ASIO full-duplex opcional en Win64), `CoreAudioNative` / `CoreAudioSession` (macOS), `JackNative` / `JackSession` (JACK / PipeWire full-duplex opcional en Linux), `Dsp` (FFT, YIN), `Analyzer` (hilo), `SynthBank` (metrónomo y nota guía) |
| `Game/` | `SongPlayer`, `GameSession`, `GameJudge` (puntúa lo que tocas), utilidades de acordes |
| `Convert/` | lector de `.psarc`, lector de arreglos XML / SNG, decodificador integrado `WemDecoder` (`.wem` → `.ogg`) y conversor |
| `Ui/` | `Main` (raíz), `Highway3D` (el mástil 3D), `HudOverlay`, `GameScreen`, menú / biblioteca / resultados, diálogos |
| `Tests/` | `SelfTest` (lectores, DSP, ida y vuelta, conversión `.psarc`) |

Los shaders están en `shaders/` (gemas de neón, marcos, suelo, fondo animado e iluminación del cartel del menú).
El tema de los menús se define en `src/Ui/Stage.cs` y `src/Ui/UiSkin.cs`. Las ilustraciones y las fuentes Fira Sans se incluyen en `art/` con la [licencia de las fuentes](art/OFL.txt).
La interfaz se construye en código (sin un `.tscn` por pantalla); `scenes/Main.tscn` solo contiene el nodo `Main`.

## Pruebas

Ver los comandos en [README.md](README.md#tests). `GPG_TEST=1` usa ficheros `test_*.json` para no tocar tu progreso.

## Practicar desde la pantalla de juego

* La barra de color que sigue al número del traste indica cuánto dejar sonar la cuerda. Se acorta hasta llegar a la cuerda. Si aparecen dos notas iguales seguidas, vuelve a pulsar la cuerda con cada número. Las notas ligadas, entre paréntesis, continúan sin otra pulsación.
* **Aprender** deja tocar hasta 200 ms antes o después sin interrumpir el acompañamiento. Verás «Adelantado», «A tiempo» (±40 ms) o «Atrasado». Si falta la nota o el acorde, la canción espera hasta que aciertes o saltes el objetivo. Pulsa **H** para oírlo y **N** para saltarlo. El resumen distingue los objetivos completados, los que salieron a la primera y los omitidos.
* **L** activa la repetición del compás actual o sale del bucle. Arrastra en la barra superior para repetir varios compases. **R** reinicia la canción o el bucle y **T** abre el afinador.
* **Controles** despliega la pista, el selector de compás y las ayudas visuales. Si la canción incluye audio, puedes ajustar su volumen en los tres modos. Escuchar y Reto también permiten ajustar el metrónomo y la guía automática.
* Los récords corresponden a **Reto** desde el inicio, con la pista original y al menos el 100 % de velocidad. Practicar también da XP. En resultados, elige un compás en el gráfico y pulsa **Practicar** para repetirlo en Aprender con un compás de contexto a cada lado cuando sea posible.
* En Ajustes puedes activar **Usar la guitarra en pausa y resultados**. La primera cuerda retrocede, la sexta avanza y un rasgueo selecciona. Espera un segundo al abrir la pantalla.

Prueba automatizada del recorrido de práctica con datos temporales en Linux.

```bash
XDG_DATA_HOME="$(mktemp -d)" GPG_TEST=1 godot-mono --headless --path . -- --library-test
# Cola de 10.001 archivos, cancelación, 2.000 conversiones sintéticas y filtros
XDG_DATA_HOME="$(mktemp -d)" GPG_TEST=1 godot-mono --headless --max-fps 120 --path . -- --converter-test
XDG_DATA_HOME="$(mktemp -d)" GPG_TEST=1 godot-mono --headless --path . -- --practice-test
XDG_DATA_HOME="$(mktemp -d)" GPG_TEST=1 godot-mono --headless --max-fps 100 --path . -- --timing-test
XDG_DATA_HOME="$(mktemp -d)" GPG_TEST=1 godot-mono --headless --max-fps 100 --path . -- --repeat-test
```
