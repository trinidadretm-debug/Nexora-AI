---
name: flutter
description: "Programar o corregir aplicaciones Flutter y Dart para Android, iOS, web y escritorio."
---

# Flutter y Dart

**Antes de escribir:** `pubspec.yaml`, `analysis_options.yaml`, el gestor de estado (Provider, Riverpod, Bloc) y `flutter doctor`.

**Código**
- Widgets pequeños y `const` siempre que se pueda. Divide en clases, no en funciones que devuelven widgets.
- El estado local con `setState`; el compartido, con el gestor que ya use el proyecto.
- Libera controladores, escuchas y suscripciones en `dispose`.
- Tras un `await`, comprueba `mounted` antes de usar `context` o `setState`.
- No crees el `Future` dentro de `build`: se repetiría en cada repintado.
- Listas largas con `ListView.builder`. Diseño adaptable con `LayoutBuilder`.
- JSON con tipos y valores ausentes contemplados. Tiempo límite y error visible en cada petición.
- Sesiones en `flutter_secure_storage`, no en `shared_preferences`.

**Errores típicos:** `RenderFlex overflowed` (usa `Expanded` o permite desplazar), lista sin altura dentro de una columna, claves ausentes al reordenar, permiso de Internet ausente en el manifiesto de publicación.

**Comprobar:** `dart format`, `flutter analyze`, `flutter test` y `flutter build apk --debug`. El APK queda en `build/app/outputs/flutter-apk/`. Compilar para iOS requiere un Mac.

Sigue la versión y el estilo que ya usa el proyecto antes que estas recomendaciones. Si dudas de una API, consulta su documentación oficial con `web_search` y `web_fetch`.
