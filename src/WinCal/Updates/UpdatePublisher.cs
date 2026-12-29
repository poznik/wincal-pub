using System.Diagnostics;
using System.IO;
using System.Reflection.PortableExecutable;

namespace WinCal.Updates;

/// <summary>Подписанный выпуск может обновиться только с тем же доверенным сертификатом.</summary>
internal static class UpdatePublisher
{
    internal static bool Verified(string installed, string setup)
    {
        using var exe = File.OpenRead(installed);
        using var reader = new PEReader(exe);
        var header = reader.PEHeaders.PEHeader ?? throw new InvalidDataException();
        // У старых сборок нет удостоверения издателя. Для них сохраняется
        // прежняя проверка SHA-256 по метаданным выпуска GitHub.
        if (header.CertificateTableDirectory.Size == 0) return true;

        // Проверяем Authenticode обоих файлов средствами Windows. Имена файлов
        // передаются как данные, командная строка не содержит подстановок.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
            @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", """
                $ErrorActionPreference = 'Stop'
                $old = Microsoft.PowerShell.Security\Get-AuthenticodeSignature -LiteralPath $env:WINCAL_INSTALLED
                $new = Microsoft.PowerShell.Security\Get-AuthenticodeSignature -LiteralPath $env:WINCAL_SETUP
                if ($old.Status -ne 'Valid' -or $new.Status -ne 'Valid') { exit 1 }
                if (!$old.SignerCertificate -or !$new.SignerCertificate) { exit 1 }
                if (!$old.SignerCertificate.Equals($new.SignerCertificate)) { exit 1 }
                exit 0
                """ },
        };
        start.Environment["WINCAL_INSTALLED"] = installed;
        start.Environment["WINCAL_SETUP"] = setup;
        start.Environment["PSModulePath"] = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules");
        using var check = Process.Start(start) ?? throw new IOException();
        if (check.WaitForExit(20_000)) return check.ExitCode == 0;
        check.Kill(entireProcessTree: true);
        return false;
    }
}
