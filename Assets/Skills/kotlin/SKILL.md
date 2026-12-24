---
name: kotlin
description: "Programar o corregir Kotlin y aplicaciones Android nativas con Jetpack Compose."
---

# Kotlin y Android

**Antes de escribir:** `build.gradle.kts`, `libs.versions.toml`, `minSdk` y si usa Compose o vistas XML. Comprueba `JAVA_HOME` y `ANDROID_HOME`; no cambies versiones de Gradle sin necesidad.

**Kotlin**
- `val` por defecto, `data class`, `sealed interface` para estados y `when` sin `else`.
- Evita `!!`: usa `?.`, `?:` o `requireNotNull` con mensaje.
- Corrutinas con alcance propio (`viewModelScope`), nunca `GlobalScope`. No captures `CancellationException` sin relanzarla.

**Android**
- El estado vive en el `ViewModel` como `StateFlow`; la pantalla lo lee con `collectAsStateWithLifecycle`.
- Compose: eleva el estado, `remember` para conservar, `rememberSaveable` para rotación, claves en `LazyColumn`.
- Red y base de datos fuera del hilo principal, con tiempo límite y mensaje sin conexión.
- Datos sensibles cifrados con Keystore. Nada de claves en el código: un APK se puede abrir.
- Pide permisos cuando se usan y contempla que los nieguen.

**Errores típicos:** guardar un `Context` de actividad, recoger un `Flow` sin tener en cuenta el ciclo de vida, textos fuera de `strings.xml`, HTTP sin cifrar bloqueado por el sistema.

**Comprobar:** `.\gradlew.bat testDebugUnitTest lintDebug assembleDebug`. El APK queda en `app/build/outputs/apk/debug/`. No firmes versiones de publicación ni crees claves sin permiso.

Sigue la versión y el estilo que ya usa el proyecto antes que estas recomendaciones. Si dudas de una API, consulta su documentación oficial con `web_search` y `web_fetch`.
