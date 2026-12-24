---
name: csharp
description: "Programar o corregir C# y .NET: ASP.NET Core, Entity Framework, WPF, WinUI y consola."
---

# C# y .NET

**Antes de escribir:** `.csproj` (versión de destino, `Nullable`), `Directory.Build.props`, `.editorconfig` y `dotnet --version`.

**Código**
- Referencias que aceptan nulos activadas; resuelve los avisos en lugar de silenciarlos con `!`.
- `async` hasta el final: sin `.Result` ni `.Wait()`, que bloquean. `async void` solo en eventos. Acepta y pasa `CancellationToken`.
- `using` para lo que se libera. `HttpClient` reutilizado o con `IHttpClientFactory`.
- `record` para datos, `decimal` para dinero, `DateTimeOffset` para instantes.
- `StringComparison` explícito al comparar textos y `CultureInfo.InvariantCulture` al guardar números: en un Windows en español, `1.5` puede leerse como 15.

**ASP.NET Core y EF Core:** valida la entrada, `ProblemDetails` para errores, autorización por política. `AsNoTracking` en lecturas, `Include` o proyección para evitar consultas repetidas, `DbContext` por petición, migraciones revisadas antes de aplicar.
**Escritorio:** toca la interfaz solo desde su hilo, trabajo pesado en `Task.Run`, MVVM si el proyecto lo usa.

**Errores típicos:** enumerar dos veces un `IEnumerable`, eventos sin quitar, `catch (Exception)` vacío, captura de la variable del bucle `for`.

**Comprobar:** `dotnet build` sin avisos nuevos y `dotnet test`. Cierra la aplicación antes si bloquea los archivos.

Sigue la versión y el estilo que ya usa el proyecto antes que estas recomendaciones. Si dudas de una API, consulta su documentación oficial con `web_search` y `web_fetch`.
