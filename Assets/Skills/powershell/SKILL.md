---
name: powershell
description: "Escribir o corregir scripts de PowerShell y CMD para automatizar tareas en Windows."
---

# Scripts de Windows

**Antes de escribir:** averigua si se ejecutará en Windows PowerShell 5.1 o en PowerShell 7. En 5.1 no existen `&&`, `||`, `??` ni `? :`.

**Código**
- Empieza con `param(...)` con tipos, `Set-StrictMode -Version Latest` y `$ErrorActionPreference = 'Stop'`.
- Los programas externos no lanzan excepciones: revisa `$LASTEXITCODE` después de cada uno.
- Rutas con `Join-Path` y `-LiteralPath`; entre comillas si tienen espacios. `$PSScriptRoot` para archivos junto al script.
- Cmdlets con nombre completo, sin alias. Devuelve objetos, no texto con formato.
- Codificación explícita: `-Encoding utf8`. En 5.1 guarda el `.ps1` con BOM si lleva tildes.
- Argumentos en una lista, no montando un texto. No uses `Invoke-Expression`.

**Cuidado**
- Todo lo que borre, mueva o cambie el sistema admite `-WhatIf` (`SupportsShouldProcess`) y se prueba así primero.
- Antes de un `Remove-Item -Recurse`, comprueba que la ruta no está vacía y que es la esperada.
- Contraseñas con `Get-Credential` o el almacén de Windows, nunca en el script.
- No cambies la directiva de ejecución ni desactives protecciones para que funcione.

**CMD:** `setlocal`, `"%~dp0"` para la carpeta del script, `if errorlevel 1 exit /b 1` y `call` al ejecutar otro `.cmd`.

**Comprobar:** `Invoke-ScriptAnalyzer` si está instalado y una ejecución con datos de prueba, también con rutas con espacios.

Sigue la versión y el estilo que ya usa el proyecto antes que estas recomendaciones. Si dudas de una API, consulta su documentación oficial con `web_search` y `web_fetch`.
