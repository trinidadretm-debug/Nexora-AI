---
name: fix-conflicts
description: "Resolver conflictos de merge o rebase en Git conservando la intención de ambos lados."
---

# Resolver conflictos

1. `git status` para saber si es merge, rebase o cherry-pick y qué archivos están en conflicto. En un rebase, «ours» es la rama base y «theirs» tus commits.
2. En cada archivo mira qué quería cada lado: `git log --merge -p -- archivo`.
3. Combina ambas intenciones. No elijas un lado entero sin haber entendido el otro.
4. Archivos de bloqueo (`package-lock.json`, `composer.lock`): toma una versión y regenéralos con su herramienta.
5. Comprueba que no queden marcas `<<<<<<<`, compila y ejecuta las pruebas. También puede haber errores en archivos sin conflicto.
6. `git add` de lo resuelto y continúa. Si una decisión es de negocio, pregúntala.

Si se complica, `git merge --abort` o `git rebase --abort` devuelven el estado anterior: avisa antes de usarlos si ya hay trabajo hecho.
