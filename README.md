# Nexora AI

Aplicación de escritorio 100 % nativa para Windows 11 (C# / WinUI 3 / Windows App SDK, MVVM con CommunityToolkit.Mvvm) para un agente de ingeniería de software autónomo de larga duración. Paleta Solarized Dark con alternancia a Solarized Light.

**[Descargar el instalador para Windows](https://github.com/trinidadretm-debug/Nexora-AI/releases/latest)** (64 bits; no necesita instalar .NET). No está firmado, así que Windows puede mostrar un aviso de «editor desconocido».

## Capturas

### Una tarea completa

El agente dice qué va a hacer, marca cada paso, levanta la web y la prueba en el navegador integrado.

![Tarea completada](docs/capturas/tarea-completada.png)

### Laboratorio de pruebas con MySQL

Cada proyecto puede tener su propio MySQL, aislado del tuyo y en un puerto libre desde el 9000.

![Laboratorio con MySQL](docs/capturas/laboratorio-mysql.png)

### Preguntas con opciones

Cuando una decisión es tuya, pregunta y espera tu respuesta.

![Pregunta al usuario](docs/capturas/pregunta-al-usuario.png)

Al escribir `/` eliges una de las 50 habilidades incluidas:

![Menú de habilidades](docs/capturas/habilidades.png)

### Capacidades y seguridad

Tú decides qué puede usar: terminal, navegador, escritorio, subagentes e Internet.

![Capacidades](docs/capturas/capacidades.png)

## Arquitectura (rediseño)

- `Themes/Solarized.xaml`: diccionarios de tema Dark/Light y estilos de controles nativos.
- `MainPage.xaml`: tres paneles redimensionables. Izquierda: proyectos e hilos (TreeView + SQLite), servidores MCP y telemetría. Centro: flujo autónomo y composer. Derecha: CAMBIOS (Git), HERRAM. MCP y PLAN.
- `ViewModels/`: `MainViewModel` (proyectos, ejecución, inspector) y los elementos de la línea de tiempo (pasos de razonamiento, cajón `<think>`, píldoras de herramientas, archivos editados, tarjetas de Guardrail).
- `Agent/`: cliente MCP JSON-RPC 2.0 (stdio y Streamable HTTP/SSE) y gestor `mcp.json`, terminal PowerShell 7/CMD con salida en vivo, Guardrails, búsqueda regex paralela, herramientas de plan y Git.
- `Telemetry/HardwareMonitor.cs`: GPU/VRAM por DXGI y contador "GPU Adapter Memory", RAM con `GlobalMemoryStatusEx` y CPU con `PerformanceCounter`.
- `Data/AppDatabase.cs`: SQLite (`%LOCALAPPDATA%\NexoraAI\nexora.db`) para proyectos, hilos y plan. Los hilos del antiguo `state.json` se migran solos.
- `Services/`: motor ReAct/tool-calling existente (streaming SSE, `reasoning_content`/`<think>`, uso de tokens) y modo de autonomía "Acceso total".

## Versiones e instalador

- La versión vive solo en `<Version>` de `NexoraAI.csproj`. Se refleja en el ejecutable, el manifiesto, la barra de título, **Configuración → Apariencia → Acerca de** y el instalador.
- Cada compilacion del instalador incrementa automaticamente la version patch en el proyecto y el manifiesto. Para funciones nuevas o cambios grandes, elige `minor` o `major` (requiere Inno Setup 6.7+):

  ```powershell
  .\installer\build-installer.ps1               # incrementa patch automaticamente
  .\installer\build-installer.ps1 -Bump minor   # funciones nuevas  1.0.1 -> 1.1.0
  .\installer\build-installer.ps1 -Bump major   # cambios grandes   1.1.0 -> 2.0.0
  ```

  Genera `installer\output\NexoraAI-Setup-<versión>-x64.exe` (autocontenido: incluye .NET y Windows App SDK).
- El instalador usa un `AppId` fijo: cada versión nueva actualiza la anterior (cierra la app, reemplaza los binarios y conserva proyectos, hilos y ajustes de `%LOCALAPPDATA%\NexoraAI`). No cambies el `AppId` de `installer\NexoraAI.iss`.
- Icono e imágenes del asistente: `installer\tools\make-icons.ps1` (los regenera la compilación; usa `-SkipIcons` para omitirlo).
## Lo que ya funciona

- Conversación con un proveedor compatible con OpenAI Chat Completions, incluyendo salida en streaming, selección de modelo y nivel de razonamiento.
- Claves guardadas con Windows Credential Manager; historial y preferencias en `%LOCALAPPDATA%\NexoraAI\state.json`.
- Historial local de tareas, temas, selección de carpeta de trabajo, estado y rama de Git, y contexto de archivos de texto adjuntos.
- Herramientas del agente para listar archivos, buscar texto, leer por líneas y editar coincidencias exactas con diff y respaldo. Las comprobaciones disponibles son `dotnet build/test`, `npm/pnpm test/build` y consultas de Git.
- **Edición:** `workspace_edit_file` y `workspace_multi_edit` (varios cambios en una llamada, todo o nada, con `replace_all`), y `fs_manage` para mover, copiar, crear carpetas o enviar a la Papelera.
- **Navegación del código:** `fs_glob`, `fs_read_many`, `fs_regex_search`, `code_outline` (clases y funciones), `code_find_symbol` (definición y usos) y `git_inspect` (status, diff, log, show y blame, solo lectura).
- **Internet y APIs:** `web_search` (DuckDuckGo, sin clave), `web_fetch` (solo direcciones públicas) y `http_request` (solo `localhost`). Fuera de Acceso total se pide permiso la primera vez que se visita cada sitio. Se desactivan en **MCP + Guardrails**.
- **Forma de trabajar:** `todo_write` (tarjeta de tareas: el agente dice qué va a hacer y marca cada paso; si intenta terminar con pasos abiertos, recibe un aviso), `ask_user` (pregunta con opciones) y `view_image` (imágenes del proyecto, con modelos de visión).
- **Encargos largos:** lo que pediste se envía siempre al modelo, literal, aunque el hilo tenga cientos de mensajes o cierres y abras Nexora. Si diste una estructura de carpetas, comprueba en el disco qué falta y la repasa antes de terminar; si no, organiza el proyecto primero.
- **Pasos más rápidos con modelos locales:** cada petición empieza igual que la anterior y lo que cambia va al final, para que el servidor reutilice lo que ya leyó en lugar de releer toda la conversación en cada acción.
- **Trabajo por etapas:** un encargo grande se reparte en etapas que se hacen y comprueban una a una. Al cerrar cada etapa se resume lo anterior, para que un modelo local con poco contexto pueda terminarlo; «continúa» sigue por la etapa pendiente.
- **Revisión visual de webs:** el agente recorre todas las páginas de tu web local en escritorio y móvil, en tema claro y oscuro y con el menú abierto, y encuentra textos invisibles, poco contraste, menús sin estilos o sin fondo, carruseles que repiten imagen, zonas vacías, desbordes, imágenes y enlaces rotos. No termina un cambio en la web sin pasarla.
- **Retoma sola:** si Nexora se cierra a mitad de un trabajo, al abrirla continúa donde se quedó; si la detuviste tú, no.
- **Avance real:** un arreglo marcado como hecho sin haber cambiado los archivos que le tocan vuelve a pendiente, y si el agente solo relee archivos se le pide que edite ya.
- **Archivos protegidos:** si un comando de consola deja vacío un archivo del proyecto, Nexora recupera su contenido y avisa.
- **Dictado:** pulsa el micrófono y habla; cada frase se escribe en el mensaje al hacer una pausa. La transcripción se hace en tu PC con [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) y el modelo [Parakeet](https://huggingface.co/nvidia/parakeet-tdt-0.6b-v3) de NVIDIA (CC BY 4.0): gratis, sin clave y sin enviar tu voz a Internet. La primera vez descarga 513 MB y ocupa unos 700 MB en disco.
- **Narrador:** en automático usa primero una voz local y gratuita, que se descarga sola la primera vez que habla (o con un botón en Configuración): de mujer ([Piper](https://github.com/rhasspy/piper)) o de hombre ([Supertonic 3](https://github.com/supertone-inc/supertonic), con [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx)); después Gemini, Azure Speech (Jorge, Dalia…) y Google Cloud, según las claves que tengas, y por último las voces de Windows. Si una falla, sigue la siguiente. Cada voz tiene su botón para probarla.
- **Habilidades (`SKILL.md`):** en **⋯ Más → Habilidades** puedes pegar el código de un `SKILL.md`, añadir un archivo, un `.zip` o una carpeta (también con varias), crear habilidades nuevas, editarlas, desactivarlas y quitarlas. El agente las carga con `skill_load` cuando la tarea encaja o cuando escribes `/nombre`, y puede leer los archivos que las acompañan. Al escribir `/` en el mensaje aparece la lista. Nexora trae ya las más habituales: `code-review`, `debug`, `test`, `simplify`, `refactor`, `security-review`, `performance`, `explain`, `init`, `plan`, `project-structure`, `large-tasks`, `verify`, `commit`, `pr`, `fix-conflicts`, `release-notes`, `update-deps`, `fullstack-app-builder`, `android-apk`, `frontend-design`, `web-test`, `api-design`, `database`, `accessibility`, `docker`, `write-docs`, `deep-research`, `excel`, `word`, `pdf`, `slides`, `mcp-builder`, `skill-creator` y `find-skills` (busca e instala otras de skills.sh, siempre con tu permiso; si un trabajo grande no encaja con ninguna, el agente la busca sin que se lo pidas), y por lenguaje `python`, `typescript`, `react`, `php`, `java`, `csharp`, `cpp`, `go`, `rust`, `kotlin`, `flutter` y `powershell`; para el PC, `windows-apps`, `windows-control` y `windows-maintenance`; puedes personalizarlas. Las tuyas se guardan en `%LOCALAPPDATA%\NexoraAI\skills` y valen para todos los proyectos; las de un proyecto se leen de `.nexora/skills`, `.claude/skills` o `.agents/skills`. Añade solo habilidades de confianza.
- **Normas del proyecto:** `AGENTS.md`, `CLAUDE.md`, `.nexora/rules.md`, `.github/copilot-instructions.md` y `.cursorrules` se añaden al contexto. Un `AGENTS.md` en `%LOCALAPPDATA%\NexoraAI` vale para todos los proyectos.
- Cada tarea conserva su carpeta. El inspector muestra el último resultado y permite abrir el registro de ejecución en SQLite. Las conversaciones existentes sin carpeta deben vincularse desde **Abrir espacio de trabajo**.
- Si una ejecución se pausa o se interrumpe, **Reanudar ejecución** usa el mismo espacio de trabajo, modelo y permisos. Un paso interrumpido se marca como incierto para que el agente compruebe el estado antes de repetirlo. Cerrar la app detiene el proceso del agente.
- Tras editar, el motor busca una comprobación satisfactoria. El registro distingue cambios verificados, pendientes e interrumpidos y conserva los códigos de salida observados.
- **Control del PC** (se activa en **MCP + Guardrails → Control gráfico de Windows**): `computer_screenshot` (captura que el modelo analiza, con zoom para apuntar con precisión; necesita visión), `computer_mouse` (clic, doble clic, arrastrar, rueda, con un puntero propio azul «Nexora» que señala el punto antes de actuar y devuelve tu ratón a su sitio), `computer_keyboard` (escribir o pulsar teclas en cualquier app), `computer_open` (programas, archivos y webs) y controles por UI Automation. Cada acción pide confirmación, salvo en Acceso total con **Escritorio sin confirmaciones**. También funciona en consolas, donde Guardrails sigue revisando los comandos. No escribe contraseñas y no puede accionar la ventana de Nexora. Las webs se abren en el navegador predeterminado de Windows.
- **Navegador integrado:** `panel_browser` abre, lee, pulsa, rellena y captura páginas en el panel derecho de Nexora, y muestra los errores de la página. No necesita Node.js.
- **Imágenes para el proyecto:** `image_generate` crea ilustraciones, fondos o portadas con un generador de este equipo y las guarda en el proyecto. Reconoce LlamaDesk (Configuración → Imágenes), servidores con `/v1/images/generations` (LocalAI, sd-server) y Automatic1111/Forge; si ninguno responde, no aparece.
- **Android:** `android_app` abre el emulador sin guardar cambios en él, instala el APK, lo abre, enseña la pantalla, toca, escribe y detecta cierres; también sirve con un móvil conectado por USB. Encuentra solo el SDK y el Java de Android Studio.
- **Conocer el PC:** `app_list` busca las aplicaciones instaladas (escritorio y Microsoft Store), las analiza (carpeta, tamaño real, firma, procesos, inicio con Windows y servicios) y muestra cuáles tienen actualización; `system_info` resume Windows, discos, memoria y procesos. Solo leen y avisan antes de enviar esos datos al modelo.
- **Conseguir lo que falta:** `app_install` busca e instala programas con winget y `file_download` descarga archivos https al proyecto con su huella SHA-256. Piden confirmación, salvo en **Acceso total sin confirmaciones**.
- **Laboratorio de pruebas con MySQL:** `lab_start` arranca un MySQL/MariaDB propio de cada proyecto y `lab_sql` lo consulta. Usa datos y puerto aparte, solo se abre a este equipo y no toca el MySQL que ya tengas en el 3306. Aprovecha el programa de XAMPP, Laragon, WAMP, MySQL o MariaDB; si no hay ninguno, descarga MariaDB portátil de mariadb.org y comprueba su huella. Puede importar un `.sql` y pasa la conexión a consolas, comprobaciones y servidores en `DB_HOST`, `DB_PORT`, `DB_DATABASE`, `DB_USERNAME`, `DB_PASSWORD` y `DATABASE_URL`. Aísla la base de datos, no los programas: el código del proyecto se ejecuta con tus permisos.
- **Puertos sin choques:** con `{port}` en el comando, Nexora elige un puerto libre de 4 cifras desde el 9000 y evita los habituales (9000, 9090, 9200…).
- **Probar el trabajo:** `server_start` levanta el servidor del proyecto, `server_logs` lee sus errores y `server_stop` lo detiene. Con **Control de navegador**, Playwright usa tu navegador predeterminado (Chrome, Edge u otro Chromium) y el modelo ve sus capturas.
- **Avisos:** Windows avisa cuando el agente termina o necesita tu permiso y Nexora no está a la vista, y un botón ofrece descargar la versión nueva cuando la hay. Se desactivan en **Configuración → Apariencia → Avisos**.
- **Respuestas a medias:** si el modelo se corta por la conexión o por su límite de longitud, el agente le pide que siga en lugar de dar el trabajo por terminado.
- Modos de permiso: lectura, asistido (confirmación por edición o comprobación), autónomo (ediciones directas, con aprobación para ejecutar código del proyecto) y acceso total. Con Guardrails activos, acceso total solicita confirmación para cada comando de terminal y comprobación que ejecute código.
- Cada llamada a un servidor MCP solicita confirmación porque el cliente no puede determinar de forma fiable si una herramienta externa modifica datos o servicios.
- Límites de tamaño, restricciones de extensión de texto, bloqueo de nombres/rutas de credenciales, rechazo de enlaces simbólicos internos, límite de rondas de herramientas y cancelación.

## Ejecutar en desarrollo

Requiere Windows, .NET 10 SDK y el entorno de Windows App SDK configurado.

```powershell
dotnet restore
dotnet build
```

Para ejecutar una versión empaquetada en desarrollo, habilita Developer Mode de Windows y utiliza `winapp run` según `AGENTS.md`. También se puede crear un publish unpackaged local con los parámetros usados por el proyecto; el paquete MSIX se debe preparar y firmar antes de distribuir.

## Pruebas del agente

En Windows, con .NET 10, Node.js y los lanzadores `npm.cmd` y `pnpm.cmd` en PATH:

```powershell
dotnet run --project Tests/Nexora.Smoke
```

`pnpm` es opcional: si no está instalado, su comprobación se omite y se indica en la salida.

Las pruebas crean un proyecto temporal, reproducen un fallo de JavaScript, aplican un parche y repiten la comprobación. También simulan una interrupción para verificar el registro y la recuperación. Para incluir la prueba con Qwen3.5-4B, inicia LM Studio en el puerto 1234 con el modelo `qwen3.5-4b`, establece `$env:NEXORA_LIVE_LM_TEST = '1'` y ejecuta el mismo comando. Con `$env:NEXORA_LIVE_WEB_TEST = '1'` se comprueban además la búsqueda y la lectura reales en Internet.

## Proveedor

Abre **Configuración → Proveedores**, elige el servicio y pega su clave API si la solicita. Nexora consulta la lista de modelos automáticamente. Selecciona uno y pulsa **Guardar**. Las claves y el último modelo seleccionado se recuerdan por proveedor.

- **Locales:** LM Studio (`localhost:1234`), Ollama (`localhost:11434`) y FreeLLMAPI (`localhost:31415`, o `3001` en versiones anteriores). Inicia el servidor correspondiente. En LM Studio y Ollama la clave se puede omitir cuando el servidor lo permite. FreeLLMAPI usa su clave unificada.
- **En la nube:** ChatGPT (OpenAI), Claude, Gemini, Groq, DeepSeek, Mistral y OpenRouter. Al usar un proveedor en la nube, el prompt, los adjuntos y los archivos que el agente lea se envían a ese servicio.

## Límites actuales y siguientes fases

1. **Aislamiento de procesos:** ejecutar compilaciones en un entorno con permisos de archivos y red limitados. El ejecutor actual tiene una lista fija, tiempo máximo y salida limitada. Las comprobaciones aprobadas se ejecutan con los permisos del usuario de Windows.
2. **Control de escritorio de producción:** OCR para modelos sin visión, Windows Graphics Capture y permisos por aplicación.
3. **Edición revisable:** añadir deshacer desde la interfaz, parches de varios archivos y una vista que agrupe los cambios de la ejecución.
4. **Agentes de navegador:** Playwright con perfiles aislados, gestión de descargas y confirmación antes de enviar formularios o efectuar acciones externas.
5. **Proveedores y protocolos:** adaptadores nativos OpenAI/Anthropic/Gemini/local, selector de capacidades, streaming/tool compatibility y MCP con lista explícita de servidores y permisos por herramienta.
6. **Persistencia y recuperación:** completar la migración del historial a SQLite, exportar tareas y ejecutar el motor en un proceso independiente de la interfaz.
7. **Preparación para distribución:** instalador MSIX firmado, actualización automática, diagnósticos con redacción de datos, accesibilidad, pruebas automatizadas y firma del editor.

No se debe describir el producto como equivalente completo a Codex hasta implementar aislamiento de ejecución, edición revisable, compatibilidad robusta de proveedores y cobertura de pruebas/paquete.


## Licencia

[MIT](LICENSE)
