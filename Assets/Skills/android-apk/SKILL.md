---
name: android-apk
description: "Crear, compilar, instalar y probar aplicaciones Android (APK) en un emulador o en un móvil conectado."
---

# Crear, compilar y probar un APK

## 1. Entorno
`android_app` con `status` dice qué SDK, Java, emuladores y dispositivos hay. Si falta algo:
- Sin SDK: `app_install` con `Google.AndroidStudio`; el usuario debe abrirlo una vez para que descargue el SDK.
- Faltan piezas: `sdkmanager "platform-tools" "platforms;android-36" "build-tools;36.0.0"`. Las licencias las acepta el usuario.
- Gradle necesita Java 17 o superior. Si aparece «Unsupported class file major version» o «requires Java 17», es el Java equivocado: usa el que indica `status` en `JAVA_HOME`. Al revés también falla: Java 25 exige Gradle 9.1 o posterior, y con uno anterior el único aviso es «What went wrong: 25.0.x». Sube la versión del envoltorio o usa un JDK 21 (`app_install` con `EclipseAdoptium.Temurin.21.JDK`).

## 2. Proyecto
**Si ya existe**, identifica su tipo y usa su propio sistema:

| Señal | Compilar | APK |
|---|---|---|
| `gradlew.bat` | `.\gradlew.bat assembleDebug --console=plain` | `app/build/outputs/apk/debug/` |
| `pubspec.yaml` | `flutter build apk --debug` | `build/app/outputs/flutter-apk/` |
| `capacitor.config` | `npm run build`, `npx cap sync android` y Gradle en `android/` | `android/app/build/outputs/apk/debug/` |
| React Native o Expo con `android/` | Gradle en `android/` | `android/app/build/outputs/apk/debug/` |

En React Native, el APK de depuración busca el código en el servidor Metro: para probarlo suelto compila `assembleRelease`, si el proyecto lo permite.

**Si es nuevo**, elige según lo pedido: Kotlin con Compose para una app nativa; Capacitor si ya hay una web; Flutter si también quiere iOS. Crea primero una pantalla mínima que compile y ábrela en el emulador; añade funciones después.

- Archivos mínimos en Gradle: `settings.gradle.kts`, `build.gradle.kts`, `gradle.properties`, `app/build.gradle.kts`, `app/src/main/AndroidManifest.xml` y la actividad con `android:exported="true"`.
- Las versiones de Gradle, el complemento de Android, Kotlin y `compileSdk` deben ser compatibles entre sí: consúltalas en developer.android.com, no las inventes. Usa una plataforma que aparezca en `status`.
- Falta el envoltorio `gradlew.bat`: genéralo con `gradle wrapper`. Si no hay `gradle`, busca uno en `%USERPROFILE%\.gradle\wrapper\dists` o descarga el oficial de services.gradle.org con `file_download`.
- Identificador propio (`com.empresa.app`), nunca `com.example`. Icono y nombre propios.

## 3. Compilar
La primera vez descarga dependencias: pon `timeout_seconds` en 1200. Si falla, lee el primer «What went wrong»; repite con `--stacktrace` solo si no basta. No borres cachés a ciegas.

## 4. Probar
1. `android_app` `start`: abre el emulador sin guardar cambios. Con un móvil conectado no hace falta.
2. `install` con la ruta del APK: lo instala, lo abre y avisa si se cierra.
3. Recorre el flujo principal con `tap` por número de elemento, `type`, `key` y `swipe`. Comprueba el resultado en la pantalla que devuelve cada paso.
4. Prueba también campos vacíos, volver atrás y el error de red.
5. Si se cierra, lee la traza: la primera línea de tu paquete señala el fallo. Corrige, compila e instala de nuevo.
6. `stop` al terminar.

Un servidor del PC se ve desde el emulador en `http://10.0.2.2:PUERTO`, no en `localhost`. Android bloquea HTTP sin cifrar: permítelo solo en depuración con `network_security_config`.

## 5. Entregar
- El APK de depuración sirve para probar, no para publicar.
- Para publicar se necesita una clave de firma. Es del usuario: no la crees ni pidas su contraseña en el chat; explícale cómo generarla y configúrala fuera del repositorio. Google Play pide un `.aab` (`bundleRelease`).
- Nada de claves de API dentro de la app: un APK se puede abrir.
- Comprueba tamaño y permisos: pide solo los que se usan.

**Resumen final:** ruta y tamaño del APK, versión y `minSdk`, qué pantallas probaste y en qué Android, y qué falta. Si no se pudo probar en un dispositivo, dilo.
