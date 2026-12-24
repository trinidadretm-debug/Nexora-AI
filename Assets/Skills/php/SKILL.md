---
name: php
description: "Programar o corregir PHP, con o sin Laravel, Symfony o WordPress."
---

# PHP

**Antes de escribir:** `composer.json`, versión de PHP (`php -v`), extensiones necesarias (`php -m`) y si hay marco de trabajo. Si necesita MySQL, usa `lab_start`.

**Código**
- `declare(strict_types=1);` en archivos nuevos, tipos en parámetros y retornos, `===`.
- PDO con consultas preparadas, `ERRMODE_EXCEPTION` y `charset=utf8mb4`. Nunca variables dentro del SQL.
- Escapa al mostrar: `htmlspecialchars($x, ENT_QUOTES, 'UTF-8')`; en Blade, `{{ }}` y no `{!! !!}`.
- `password_hash` y `password_verify`. `session_regenerate_id(true)` al iniciar sesión. Token CSRF en formularios que cambian datos.
- Subidas: comprueba tipo real y tamaño, cambia el nombre y guárdalas fuera de la carpeta pública.
- Configuración en variables de entorno, fuera de la web.

**Laravel:** valida con Form Requests, permisos con Policies, `with()` para evitar consultas repetidas, `$fillable` definido, `env()` solo dentro de `config/`.
**WordPress:** `$wpdb->prepare`, `esc_html`, `sanitize_text_field`, nonces y `current_user_can`. No edites el núcleo ni el tema padre.

**Errores típicos:** texto o BOM antes de `header()`, falta de `exit` tras redirigir, `strpos(...) == false`, comparar con `==`, `=+` en lugar de `+=`.

**Comprobar:** `php -l` en cada archivo, `composer validate`, PHPUnit o Pest y PHPStan si existen. Levántalo con `php -S localhost:{port}` y mira los registros.

Sigue la versión y el estilo que ya usa el proyecto antes que estas recomendaciones. Si dudas de una API, consulta su documentación oficial con `web_search` y `web_fetch`.
