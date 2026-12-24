---
name: python
description: "Programar o corregir Python: scripts, FastAPI, Django, Flask, datos y paquetes."
---

# Python

**Antes de escribir:** mira `pyproject.toml` o `requirements.txt`, la versión de Python y el gestor (uv, poetry, pip). Usa el entorno virtual del proyecto; si no hay, `python -m venv .venv`. En Windows se ejecuta con `.venv\Scripts\python`.

**Código**
- Anota tipos en funciones públicas; `dataclass` o Pydantic para datos con estructura.
- `pathlib` para rutas y `encoding="utf-8"` siempre al abrir texto: en Windows el valor por defecto puede romper las tildes.
- Recursos con `with`. Captura excepciones concretas; nunca `except:` a secas.
- Registros con `logging`, no `print`, salvo en scripts cortos.
- Consultas SQL con parámetros. `subprocess.run([...], check=True)` sin `shell=True`.

**Errores típicos**
- Valores mutables por defecto (`def f(x=[])`).
- Modificar una lista mientras se recorre.
- Fechas sin zona horaria: usa `datetime.now(timezone.utc)`.
- Dinero con `float`: usa `Decimal`.
- Llamadas bloqueantes dentro de `async def`.
- Un archivo propio llamado como una biblioteca (`random.py`, `email.py`).

**Comprobar:** `python -m pytest`, y `ruff check` y `mypy` si el proyecto los usa. Como mínimo, `python -m compileall` y ejecutar el programa con datos reales.

Sigue la versión y el estilo que ya usa el proyecto antes que estas recomendaciones. Si dudas de una API, consulta su documentación oficial con `web_search` y `web_fetch`.
