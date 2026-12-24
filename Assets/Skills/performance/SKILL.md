---
name: performance
description: "Medir y mejorar la velocidad o el consumo de memoria de código, consultas o páginas web."
---

# Rendimiento

1. Define la medida (tiempo de respuesta, memoria, peso de página) y el caso real que va lento.
2. **Mide antes** al menos tres veces y anota la mediana. Sin medida no hay optimización.
3. Encuentra dónde se va el tiempo: perfilador, registros con tiempos, `EXPLAIN` en SQL, pestaña de red.
4. Revisa primero lo habitual: consultas dentro de bucles, índices ausentes, traer datos de más, lecturas repetidas, trabajo en serie que puede ir en paralelo, imágenes y paquetes grandes.
5. Cambia una sola cosa, mide igual y quédate con ella solo si la mejora es clara.
6. Una caché es el último recurso: decide cuándo se invalida antes de añadirla.

**Entrega:** tabla con antes y después, qué cambiaste y qué coste tiene. Incluye lo que probaste y no sirvió.
