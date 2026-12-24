---
name: windows-maintenance
description: "Diagnosticar y mantener Windows: PC lento, disco lleno, inicio, errores, red, controladores y actualizaciones."
---

# Diagnóstico y mantenimiento de Windows

**Primero medir, sin cambiar nada:** `system_info` da memoria, discos, procesos, inicio y reinicio pendiente. Después, según el problema, con `terminal_run`:

| Problema | Qué mirar |
|---|---|
| Va lento | Procesos por CPU y memoria, programas de inicio, espacio libre, temperatura si hay sensor |
| Disco lleno | `app_list` con `sort: size`, carpetas grandes del usuario, temporales, papelera |
| Se cierra o se bloquea | `Get-WinEvent -FilterHashtable @{LogName='System','Application'; Level=1,2; StartTime=(Get-Date).AddDays(-2)} -MaxEvents 30` |
| Sin Internet | `Test-NetConnection`, `ipconfig /all`, `Resolve-DnsName`: separa red, DNS y sitio |
| Puerto ocupado | `Get-NetTCPConnection -LocalPort 8080` y el proceso dueño |
| Disco o hardware | `Get-PhysicalDisk`, `Get-PnpDevice -Status Error` |
| Actualizaciones | `Get-HotFix`, `app_list` con `updates` |

**Diagnóstico:** nombra la causa con el dato que la demuestra. Si hay varias posibles, di cuál es más probable y cómo confirmarla.

**Arreglar**
- Propón primero lo reversible y explica qué cambia. Un cambio cada vez, y mide de nuevo.
- Pregunta antes de borrar archivos, cerrar programas del usuario, detener servicios, tocar el Registro o reiniciar.
- Antes de limpiar, enseña qué se borrará y cuánto ocupa. Nunca toques documentos, fotos, bases de datos ni perfiles de navegador.
- Lo que requiere administrador (`sfc /scannow`, `DISM /Online /Cleanup-Image /RestoreHealth`, `chkdsk`) lo aprueba el usuario.

**No hagas:** desactivar el antivirus, el cortafuegos o las actualizaciones; instalar «limpiadores» o «actualizadores de controladores»; aplicar trucos del Registro sin fuente oficial.

**Entrega:** estado antes y después con cifras, qué se cambió, cómo deshacerlo y qué queda pendiente.
