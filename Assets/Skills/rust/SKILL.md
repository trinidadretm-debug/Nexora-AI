---
name: rust
description: "Programar o corregir Rust: propiedad de datos, errores, asincronía y Cargo."
---

# Rust

**Antes de escribir:** `Cargo.toml` (edición, características) y si es biblioteca o programa.

**Código**
- Recibe `&str` y `&[T]`; toma propiedad solo si la necesitas. Un `clone()` para callar al compilador suele indicar un diseño mejorable.
- `Result` y `?` para errores: `thiserror` en bibliotecas y `anyhow` en programas si ya se usan. `unwrap` solo en pruebas o si es imposible que falle, con `expect` que lo explique.
- Modela los estados con `enum` y `match` sin comodín, para que el compilador avise de casos nuevos.
- Iteradores en lugar de índices. `#[derive(Debug)]` en los tipos públicos.
- Evita `unsafe`; si es necesario, bloque mínimo con un comentario `SAFETY`.

**Asincronía:** no bloquees dentro de `async` (`spawn_blocking`), no mantengas un `Mutex` estándar durante un `.await` y pon límites de tiempo.

**Errores típicos:** cortar textos por bytes en medio de una letra, desbordamiento que solo falla en depuración, `RefCell` prestado dos veces, ciclos de `Rc`.

**Leer al compilador:** empieza por el primer error y usa `rustc --explain E0502`.

**Comprobar:** `cargo fmt --check`, `cargo clippy --all-targets -- -D warnings` y `cargo test`. En Windows hacen falta las herramientas de compilación de Visual Studio.

Sigue la versión y el estilo que ya usa el proyecto antes que estas recomendaciones. Si dudas de una API, consulta su documentación oficial con `web_search` y `web_fetch`.
