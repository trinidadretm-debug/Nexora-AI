using System.Text.RegularExpressions;

namespace NexoraAI.Agent;

/// <summary>Detecta comandos destructivos antes de ejecutarlos para exigir autorización explícita.</summary>
public static class Guardrails
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    /// <summary>"git" con sus opciones globales (git -C carpeta reset --hard).</summary>
    private const string Git = @"\bgit(\.exe)?(\s+(-C\s+(""[^""]*""|'[^']*'|\S+)|-c\s+\S+|--[a-z-]+(=\S+)?))*\s+";

    /// <summary>Comienzo de una orden: línea, separador, comillas de «cmd /c "…"» o de los argumentos JSON de una herramienta.</summary>
    private const string Start = @"(^|[;&|({""'\r\n]|/c\s)\s*";

    private static readonly (Regex Pattern, string Reason)[] Rules =
    [
        (new(@"\b(Remove-Item|ri|rm|rmdir|rd|del|erase)\b[^\r\n|;&]*\s-(r|re|rec[a-z]*)\b", Options), "Borrado recursivo (Remove-Item -Recurse)"),
        (new(@"\b(Get-ChildItem|gci|ls|dir)\b[^\r\n;&|]*\s-(r|re|rec[a-z]*)\b[^\r\n;&]*\|\s*(Remove-Item|ri|rm|del|erase|rd|rmdir)\b", Options), "Borrado recursivo (Get-ChildItem -Recurse | Remove-Item)"),
        (new(@"\[(System\.)?IO\.Directory\]::Delete\b", Options), "Borrado de carpetas ([IO.Directory]::Delete)"),
        // Solo al principio de una orden: «del» también es una palabra corriente en textos en español.
        (new(Start + @"(Remove-Item|ri|rm|del|erase)\b(?=[^\r\n;&|]*\*)(?![^\r\n;&|*]*\*\.(tmp|log|bak|old|pyc|map|cache)\b[^\r\n;&|*]*($|[\r\n;&|]))", Options), "Borrado de varios archivos con comodín (*)"),
        (new(@"\|\s*((%|ForEach-Object|foreach)\s*(-Process\s*)?\{\s*)?(Remove-Item|ri|rm|del|erase)\b", Options), "Borrado de todos los archivos de una lista"),
        (new(@"\bshutil\s*\.\s*rmtree\s*\(|\bos\s*\.\s*removedirs\s*\(|\brm(Sync)?\s*\([^\r\n)]*recursive|\brmdir(Sync)?\s*\([^\r\n)]*recursive|\bFileUtils\.rm_r", Options), "Borrado de carpetas desde un script"),
        (new(@"\b(glob|iglob|rglob|listdir|scandir|walk|readdir|readdirSync)\s*\([^\r\n]*\b(remove|unlink|unlinkSync|rmSync)\s*\(|\b(remove|unlink)\s*\([^\r\n]*\b(glob|iglob|rglob|listdir|scandir|walk)\s*\(", Options), "Borrado de varios archivos desde un script"),
        (new(Start + @"((npx|pnpx|bunx)(\.cmd)?\s+(-\S+\s+)*|(pnpm|yarn)\s+(dlx|exec)\s+)?(rimraf|del-cli)\b", Options), "Borrado recursivo (rimraf)"),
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
        (new(@"\bDELETE\s+FROM\s+[\w.`\[\]]+\s*(;|\\?[""']|$)", Options), "Borrado de todas las filas de una tabla (DELETE sin WHERE)"),
        (new(@"\bgh(\.exe)?\s+(repo|release|secret|variable|gist|issue|label|cache|ssh-key|run|project)\s+(delete|delete-asset|archive|remove)\b|\bgh(\.exe)?\s+repo\s+edit\b[^\r\n;&|]*--visibility|\bgh(\.exe)?\s+api\b[^\r\n;&|]*\s(-X|--method)[\s=]*DELETE\b", Options), "Borrado o cambio de visibilidad en GitHub"),
        (new(@"\b(winget|choco|scoop)(\.exe)?\s+(uninstall|remove|rm)\b|\bmsiexec(\.exe)?\s[^\r\n;&|]*/(x|uninstall)\b|\b(Uninstall-Package|Remove-AppxPackage|Remove-AppxProvisionedPackage)\b", Options), "Desinstalar un programa"),
        (new(@"\bnetsh(\.exe)?\s+(advfirewall|firewall)\s+(?!show\b)[^\r\n;&|]*\b(set|add|delete|reset)\b|\bnetsh(\.exe)?\s+advfirewall\s+reset\b|\b(Set|New|Remove|Disable|Enable)-NetFirewall\w+|\b(Set|Add|Remove)-MpPreference\b", Options), "Cambio en el cortafuegos o el antivirus"),
        (new(@"\bschtasks(\.exe)?\s[^\r\n;&|]*/(create|change|delete)\b|\b(Register|Unregister|Set|Disable)-ScheduledTask\b", Options), "Cambio en las tareas programadas de Windows"),
        (new(@"\bsc(\.exe)?\s+(create|config|delete|stop)\s|\b(New|Set|Remove|Stop)-Service\b", Options), "Cambio en los servicios de Windows"),
        (new(@"\bnet1?(\.exe)?\s+(user|localgroup)\s[^\r\n;&|]*(/add|/delete|\*)|\b(New|Remove|Set|Disable|Enable)-LocalUser\b|\b(Add|Remove)-LocalGroupMember\b", Options), "Cambio en las cuentas de Windows"),
        (new(@"\bdocker(\.exe)?\s+(system|volume|image|container)\s+(prune|rm)\b|\bdocker([\s-])compose\b[^\r\n;&|]*\sdown\b[^\r\n;&|]*\s(-v|--volumes)\b", Options), "Borrado de datos de Docker"),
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
