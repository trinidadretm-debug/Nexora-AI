---
name: fullstack-app-builder
description: Diseña, programa y depura aplicaciones web, paneles dashboard, APIs y apps móviles (Android APK). Úsalo cuando el usuario pida crear o modificar módulos web, interfaces de administración, lógica backend o compilar paquetes APK.
allowed-tools: Read Write Edit MultiEdit Grep Glob Bash(npm:*) Bash(npx:*) Bash(./gradlew:*) Bash(git:*)
argument-hint: [web|dashboard|apk] [descripción-del-módulo]
---

# Desarrollo Full-Stack: Web, Dashboards y Apps Android (APK)

Cuando se active esta habilidad, detecta primero el tipo de objetivo (`web`, `dashboard` o `apk`) a partir de `$ARGUMENTS` o de los archivos del proyecto, y sigue estrictamente este flujo de trabajo:

## 1. Descubrimiento antes de programar
1. Inspecciona la raíz del proyecto (`package.json`, `composer.json`, `build.gradle`, `pubspec.yaml`, etc.) para identificar el stack real antes de crear archivos.
2. Revisa las convenciones existentes (estructura de carpetas, manejo de estado, clientes HTTP, autenticación por tokens y estilos).
3. Si faltan requisitos críticos (endpoints, roles de usuario o flujo de datos), haz **máximo 3 preguntas concretas** antes de escribir código.

## 2. Reglas por tipo de desarrollo

### A. Diseño Web y Dashboards
- **Arquitectura:** Separa vistas/páginas, componentes reutilizables, servicios de API y tipos/modelos.
- **UI y UX de Dashboard:**
  - Prioriza jerarquía visual clara: tarjetas KPI arriba, filtros rápidos, tablas paginadas/buscables y estados vacíos (`empty states`).
  - Implementa siempre estados de carga (`skeletons` o `spinners`), manejo de errores legible y diseño responsivo (*mobile-first*).
- **Seguridad:** Nunca guardes secretos en el frontend; valida entradas en cliente y servidor y protege rutas según rol.

### B. Aplicaciones Móviles y Compilación APK
- **Estructura y Red:**
  - Centraliza la configuración de conexión (`BASE_URL`, `API_TOKEN` o sesión) para que la app pueda vincularse dinámicamente a un panel externo sin recompilar.
  - Maneja timeouts, pérdida de conexión y almacenamiento seguro de credenciales (`EncryptedSharedPreferences`, `Keystore` o `SecureStore`).
- **Compilación y Verificación de APK:**
  - Antes de compilar, verifica variables de entorno (`ANDROID_HOME`, versión de Java/Gradle o SDK).
  - Ejecuta la compilación limpia según el stack del proyecto (por ejemplo, `./gradlew assembleDebug` o `eas build` / `flutter build apk`) y reporta la ruta exacta del `.apk` generado o el error concreto de compilación.

## 3. Estándar de entrega obligatorio
1. **Cambios atómicos:** Implementa un módulo o flujo funcional completo a la vez en lugar de dejar archivos a medias.
2. **Verificación:** Ejecuta el linter, compilación o pruebas disponibles del proyecto antes de dar la tarea por terminada.
3. **Resumen final:** Entrega una lista breve con:
   - Archivos creados o modificados.
   - Cómo probarlo o ruta del artefacto generado (URL local o ruta del `.apk`).
   - Pasos pendientes o variables de entorno requeridas.
