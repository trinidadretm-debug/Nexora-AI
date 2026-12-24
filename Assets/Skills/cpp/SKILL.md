---
name: cpp
description: "Programar o corregir C y C++: memoria, CMake, rendimiento y programas nativos."
---

# C y C++

**Antes de escribir:** `CMakeLists.txt` o proyecto de Visual Studio, estándar (C++17, 20…) y compilador. Compila antes de cambiar nada para conocer los avisos que ya había.

**C++**
- Cada recurso tiene dueño: `std::unique_ptr`, `std::vector`, `std::string`. Sin `new` ni `delete` sueltos.
- Si no necesitas destructor propio, no lo escribas; si lo escribes, define o prohíbe copia y movimiento.
- Parámetros de lectura por `const&`, `std::string_view` o `std::span`, sin guardar una vista de algo temporal.
- `enum class`, `override`, `[[nodiscard]]`, `static_cast`; variables siempre inicializadas.

**C**
- Comprueba cada `malloc`, tamaño y retorno. Libera una sola vez, en un único punto de salida.
- `snprintf` en vez de `sprintf`; nada de `gets` ni `strcpy` con datos externos.

**Errores típicos:** iteradores no válidos tras modificar un contenedor, mezclar con y sin signo, salirse por uno, desbordamiento de enteros, devolver referencia a una variable local, datos compartidos entre hilos sin protección.

**Comprobar:**
- `cmake -S . -B build` y `cmake --build build --config Debug`; después `ctest --test-dir build -C Debug --output-on-failure`.
- Avisos altos: `/W4` en MSVC, `-Wall -Wextra` en GCC y Clang.
- Memoria: `/fsanitize=address` en MSVC o `-fsanitize=address,undefined` donde esté disponible.

Sigue la versión y el estilo que ya usa el proyecto antes que estas recomendaciones. Si dudas de una API, consulta su documentación oficial con `web_search` y `web_fetch`.
