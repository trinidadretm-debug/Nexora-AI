---
name: skill-creator
description: "Crear o mejorar una habilidad SKILL.md para que el agente repita bien un tipo de trabajo."
---

# Crear habilidades

1. Pide o busca en la conversación un ejemplo real: qué se pidió, qué se hizo bien y qué hubo que corregir.
2. Escribe `.nexora/skills/<nombre>/SKILL.md`:

```markdown
---
name: nombre-en-minusculas
description: Qué hace y cuándo usarla, en una frase con las palabras que diría el usuario.
---

Instrucciones
```

3. La descripción decide cuándo se carga: incluye situaciones concretas.
4. En el cuerpo pon solo lo que el modelo no sabe o suele hacer mal: pasos, criterios, formato de entrega, trampas. Explica el porqué de las reglas raras. Menos de 200 líneas.
5. Los detalles largos van en `references/` y los pasos repetitivos en `scripts/`; cítalos desde el texto.
6. Pruébala con dos o tres peticiones reales y corrige lo que falle.

Así vale para este proyecto. Para usarla en todos, el usuario la añade en **⋯ → Habilidades → Añadir carpeta**. Sin claves ni datos personales dentro.
