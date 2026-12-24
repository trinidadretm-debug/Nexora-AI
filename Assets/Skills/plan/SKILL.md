---
name: plan
description: "Diseñar una función o un cambio grande antes de programarlo: alcance, opciones y pasos."
---

# Planificar

1. Lee el código afectado antes de opinar.
2. Resume el objetivo y qué queda fuera. Pregunta con `ask_user` solo lo que cambie el diseño, de una en una, con tu recomendación primero.
3. Si hay caminos distintos, presenta dos o tres con su coste y elige uno con el motivo.
4. Escribe el plan:
   - comportamiento esperado, incluidos los errores;
   - archivos que cambian y qué cambia en cada uno;
   - datos y compatibilidad;
   - pasos pequeños, cada uno con su comprobación;
   - riesgos y cómo dar marcha atrás.
5. Repásalo: ¿sobra algo?, ¿hay pasos que dependan de algo sin verificar?

No programes hasta que el usuario lo apruebe. En trabajos largos guarda las fases con `plan_add`.
