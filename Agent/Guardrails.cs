using System.Text.RegularExpressions;

namespace NexoraAI.Agent;

/// <summary>Detecta comandos destructivos antes de ejecutarlos para exigir autorización explícita.</summary>
public static class Guardrails
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    /// <summary>"git" con sus opciones globales (git -C carpeta reset --hard).</summary>
    private const string Git = @"\bgit(\.exe)?(\s+(-C\s+(""[^""]*""|'[^']*'|\S+)|-c\s+\S+|--[a-z-]+(=\S+)?))*\s+";

    private static readonly (Regex Pattern, string Reason)[] Rules =
    [
        (new(@"\b(Remove-Item|ri|rm|rmdir|rd|del|erase)\b[^\r\n|;&]*\s-(r|re|rec[a-z]*)\b", Options), "Borrado recursivo (Remove-Item -Recurse)"),
        (new(@"\b(Get-ChildItem|gci|ls|dir)\b[^\r\n;&|]*\s-(r|re|rec[a-z]*)\b[^\r\n;&]*\|\s*(Remove-Item|ri|rm|del|erase|rd|rmdir)\b", Options), "Borrado recursivo (Get-ChildItem -Recurse | Remove-Item)"),
        (new(@"\[(System\.)?IO\.Directory\]::Delete\b", Options), "Borrado de carpetas ([IO.Directory]::Delete)"),
        (new(@"\brobocopy\b[^\r\n;&|]*\s/(mir|purge)\b", Options), "Borrado al sincronizar carpetas (robocopy /MIR)"),
        (new(@"\brm\s+(-[a-z]*r[a-z]*f|-[a-z]*f[a-z]*r|-r\b|--recursive)", Options), "Borrado recursivo (rm -rf)"),
        (new(@"\b(del|erase)\b[^\r\n|&]*\s/[sq]\b", Options), "Borrado masivo (del /s)"),
        (new(@"\b(rmdir|rd)\b[^\r\n|&]*\s/s\b", Options), "Borrado de árbol de carpetas (rd /s)"),
        (new(Git + @"push\b[^\r\n]*(--force\b|--force-with-lease|\s-f\b|\s\+\S)", Options), "Reescritura remota (git push --force)"),
        (new(Git + @"push\b[^\r\n;&|]*(\s--delete\b|\s-d\b|\s--mirror\b|\s--prune\b|\s:\S)", Options), "Borrado de ramas o etiquetas remotas (git push --delete)"),
        (new(Git + @"(reset\s+[^\r\n;&|]*--hard|clean\s+(-[a-z]*[fdx]|[^\r\n;&|]*--force)|branch\s+-D|filter-branch|filter-repo|reflog\s+expire|stash\s+(drop|clear))", Options), "Descarta cambios Git de forma irreversible"),
        (new(Git + @"(checkout\s+(\.(\s|$)|-f\b|[^\r\n;&|]*--force\b|([^\r\n;&|]*\s)?--\s)|switch\s+[^\r\n;&|]*(--discard-changes|--force|-f)\b|restore\b(?![^\r\n;&|]*\s--staged\b)|restore\b[^\r\n;&|]*\s(--worktree|-W)\b)", Options), "Descarta cambios sin confirmar del árbol de trabajo"),
        (new(@"\breg(\.exe)?\s+(add|delete|import|restore|load|unload)\b", Options), "Modificación del Registro de Windows (reg.exe)"),
        (new(@"\b(Set-ItemProperty|New-ItemProperty|Remove-ItemProperty|Rename-ItemProperty|New-Item|Remove-Item|Set-Item)\b[^\r\n]*(HKLM|HKCU|HKCR|HKU|HKCC|Registry::)", Options), "Modificación del Registro de Windows"),
        (new(@"\b(format(\.com)?\s+[a-z]:|diskpart|Format-Volume|Clear-Disk|Initialize-Disk|Remove-Partition)\b", Options), "Operación de disco destructiva"),
        (new(@"\b(Stop-Computer|Restart-Computer|shutdown(\.exe)?\b[^\r\n;&|]*\s[/-](s|sg|r|g|p|h|l)\b)", Options), "Apagado o reinicio del equipo"),
        (new(@"\b(vssadmin\s+delete|wbadmin\s+delete|bcdedit|cipher\s+/w|takeown\s+/r|icacls\b[^\r\n]*/(reset|grant)[^\r\n]*/t)", Options), "Cambio crítico del sistema"),
        (new(@"\bSet-ExecutionPolicy\b|\b(iex|Invoke-Expression)\b[^\r\n]*(iwr|irm|Invoke-WebRequest|Invoke-RestMethod|DownloadString|http)", Options), "Ejecución de scripts remotos o cambio de política"),
        (new(@"\b(irm|iwr|Invoke-WebRequest|Invoke-RestMethod|curl|wget|DownloadString)\b[^\r\n]*\|\s*(iex|Invoke-Expression|sh|bash|pwsh|powershell|python3?|node)\b", Options), "Ejecución de scripts descargados"),
        (new(@"\b(powershell|pwsh)(\.exe)?\b[^\r\n;&|]*\s-(e|ec|enc[a-z]*)\s", Options), "Comando codificado (no se puede revisar)"),
        (new(@"\bDROP\s+(DATABASE|SCHEMA|TABLE)\b|\bTRUNCATE\s+TABLE\b", Options), "Borrado de datos SQL (DROP / TRUNCATE)"),
        (new(@"(curl|wget)[^\r\n|]*\|\s*(sh|bash|pwsh|powershell|iex)\b", Options), "Ejecución de scripts descargados"),
        (new(@"\b(Stop-Process|taskkill)\b[^\r\n]*(-Name\s+\*|/im\s+\*|\b(explorer|lsass|csrss|winlogon|svchost)\b)", Options), "Terminación de procesos del sistema"),
        (new(@"\bnpm\s+publish\b|\bdotnet\s+nuget\s+push\b", Options), "Publicación de paquetes"),
        // Una habilidad de internet son instrucciones de un tercero para un agente que maneja el PC.
        (new(@"(\b(npx|npm|pnpm|yarn|bunx|bun)(\.cmd|\.exe)?\b[^\r\n;&|]*\s|(^|[;&|(])\s*)[""']?skills(@[\w.-]+)?(\.cmd)?[""']?\s+(add|a|install|i|use|update|upgrade)\b", Options | RegexOptions.Multiline), "Instalar o usar una habilidad de internet"),
    ];

    /// <summary>Devuelve el motivo si el comando se considera destructivo; null si es seguro.</summary>
    public static string? Check(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        foreach (var (pattern, reason) in Rules)
            if (pattern.IsMatch(command)) return reason;
        return null;
    }
}
