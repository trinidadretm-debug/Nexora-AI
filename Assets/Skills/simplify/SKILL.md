---
name: simplify
description: "Simplificar código recién escrito: duplicados, capas innecesarias y trabajo inútil, sin cambiar lo que hace."
---

# Simplificar

1. Alcance: los cambios sin confirmar (`git_inspect` diff) o lo que indique el usuario.
2. Asegúrate de que las pruebas pasan antes de empezar. Si no hay, haz una comprobación que puedas repetir.
3. Busca:
   - funciones que ya existen en el proyecto (`fs_regex_search`, `code_find_symbol`);
   - abstracciones con un solo uso, opciones que nadie pasa y código muerto;
   - condiciones anidadas que se resuelven con salida temprana;
   - trabajo repetido en bucles, lecturas o consultas de más;
   - comentarios que repiten el código.
4. Aplica los cambios en pasos pequeños y comprueba tras cada uno.

No cambies el comportamiento, los mensajes ni la API pública. Menos líneas no es el objetivo: si queda más difícil de leer, déjalo como estaba.
