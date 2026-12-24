---
name: go
description: "Programar o corregir Go: servicios HTTP, línea de comandos y concurrencia."
---

# Go

**Antes de escribir:** `go.mod` (versión y módulo) y cómo organiza los paquetes. Prefiere la biblioteca estándar.

**Código**
- Trata cada error: `fmt.Errorf("leer configuración: %w", err)`; compara con `errors.Is` y `errors.As`. `panic` solo para fallos de programación.
- Interfaces pequeñas, definidas donde se usan. Acepta interfaces y devuelve tipos concretos.
- `context.Context` como primer parámetro en todo lo que espera; no lo guardes en estructuras.
- `defer` justo después de abrir, y no dentro de un bucle largo.

**Concurrencia:** toda goroutine debe tener forma de acabar. Cierra el canal quien envía. `sync.Mutex` para datos compartidos, `errgroup` para trabajo en paralelo con errores.

**HTTP:** el servidor y el cliente por defecto no tienen límite de tiempo: configúralos. Cierra `resp.Body`. Apagado ordenado con `Shutdown`.

**Errores típicos:** escribir en un `map` nulo, ocultar `err` con `:=`, un puntero nulo dentro de una interfaz que no es `nil`, `append` que modifica otro slice, campos en minúscula que no salen en el JSON.

**Comprobar:** `gofmt -l .`, `go vet ./...`, `go test ./...` y, si hay compilador de C, `go test -race ./...`.

Sigue la versión y el estilo que ya usa el proyecto antes que estas recomendaciones. Si dudas de una API, consulta su documentación oficial con `web_search` y `web_fetch`.
