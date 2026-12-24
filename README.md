# Nexora AI

Aplicación de escritorio 100 % nativa para Windows 11 (C# / WinUI 3 / Windows App SDK, MVVM con CommunityToolkit.Mvvm) para un agente de ingeniería de software autónomo de larga duración. Paleta Solarized Dark con alternancia a Solarized Light.

**[Descargar el instalador para Windows](https://github.com/trinidadretm-debug/Nexora-AI/releases/latest)** (64 bits; no necesita instalar .NET). No está firmado, así que Windows puede mostrar un aviso de «editor desconocido».

## Capturas

### Una tarea completa

El agente lleva su lista de pasos, edita, comprueba el resultado y permite deshacer toda la ejecución.

![Tarea completada](docs/capturas/tarea-completada.png)

### Preguntas con opciones

Cuando una decisión es tuya, pregunta y espera tu respuesta.

![Pregunta al usuario](docs/capturas/pregunta-al-usuario.png)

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
- **Forma de trabajar:** `todo_write` (lista de pasos visible), `ask_user` (pregunta con opciones), `view_image` (imágenes del proyecto, con modelos de visión) y `skill_load` (guías `SKILL.md` en `.nexora/skills`, `.claude/skills`, `.agents/skills` o `%LOCALAPPDATA%\NexoraAI\skills`).
- **Normas del proyecto:** `AGENTS.md`, `CLAUDE.md`, `.nexora/rules.md`, `.github/copilot-instructions.md` y `.cursorrules` se añaden al contexto. Un `AGENTS.md` en `%LOCALAPPDATA%\NexoraAI` vale para todos los proyectos.
- Cada tarea conserva su carpeta. El inspector muestra el último resultado y permite abrir el registro de ejecución en SQLite. Las conversaciones existentes sin carpeta deben vincularse desde **Abrir espacio de trabajo**.
- Si una ejecución se pausa o se interrumpe, **Reanudar ejecución** usa el mismo espacio de trabajo, modelo y permisos. Un paso interrumpido se marca como incierto para que el agente compruebe el estado antes de repetirlo. Cerrar la app detiene el proceso del agente.
- Tras editar, el motor busca una comprobación satisfactoria. El registro distingue cambios verificados, pendientes e interrumpidos y conserva los códigos de salida observados.
- Control del escritorio con Windows UI Automation por ventana. El agente puede enumerar ventanas, observar controles, activarlos y escribir con permiso. La captura y el clic por coordenadas siguen disponibles en el panel manual.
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
2. **Control de escritorio de producción:** OCR y Computer Vision, Windows Graphics Capture, coordenadas DPI-aware/múltiples monitores, panel de consentimiento persistente y verificación visual posterior. UI Automation y GDI cubren la primera base funcional.
3. **Edición revisable:** añadir deshacer desde la interfaz, parches de varios archivos y una vista que agrupe los cambios de la ejecución.
4. **Agentes de navegador:** Playwright con perfiles aislados, gestión de descargas y confirmación antes de enviar formularios o efectuar acciones externas.
5. **Proveedores y protocolos:** adaptadores nativos OpenAI/Anthropic/Gemini/local, selector de capacidades, streaming/tool compatibility y MCP con lista explícita de servidores y permisos por herramienta.
6. **Persistencia y recuperación:** completar la migración del historial a SQLite, exportar tareas y ejecutar el motor en un proceso independiente de la interfaz.
7. **Preparación para distribución:** instalador MSIX firmado, actualización automática, diagnósticos con redacción de datos, accesibilidad, pruebas automatizadas y firma del editor.

No se debe describir el producto como equivalente completo a Codex hasta implementar aislamiento de ejecución, edición revisable, compatibilidad robusta de proveedores y cobertura de pruebas/paquete.


## Licencia

[MIT](LICENSE)
