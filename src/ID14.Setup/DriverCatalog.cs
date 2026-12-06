using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace ID14.Setup;

/// <summary>
/// Makes the driver package installable on this PC without shipping any trusted certificate.
/// The package only binds Microsoft's own signed winusb.sys, but Windows still wants the INF in a
/// signed catalog. So setup builds the catalog here (the same Windows API makecat uses), creates a
/// one-off code-signing certificate, signs the catalog with Windows' own Authenticode signer and
/// deletes the private key straight away. Only the public certificate is trusted on this machine,
/// and it can never sign anything else.
/// </summary>
public static class DriverCatalog
{
    public const string CertSubject = "CN=iD14 Open Driver (this PC)";

    /// <summary>Builds and signs <paramref name="cat"/> for <paramref name="inf"/>; returns the public certificate.</summary>
    public static X509Certificate2 CreateAndSign(string dir, string inf, string cat, Action<string> log)
    {
        BuildCatalog(dir, inf, cat);
        string catPath = Path.Combine(dir, cat), cerPath = Path.Combine(dir, "id14.cer");
        File.Delete(cerPath);
        // Set-AuthenticodeSignature = SignerSignEx with the catalog SIP; the key lives only for these lines
        string script = $@"
$ErrorActionPreference = 'Stop'
$c = New-SelfSignedCertificate -Type CodeSigningCert -Subject '{CertSubject}' -CertStoreLocation Cert:\LocalMachine\My `
     -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(30)
try {{
    $r = Set-AuthenticodeSignature -FilePath '{Q(catPath)}' -Certificate $c -HashAlgorithm SHA256
    if (-not $r.SignerCertificate) {{ throw ""signing failed: $($r.StatusMessage)"" }}
    Export-Certificate -Cert $c -FilePath '{Q(cerPath)}' -Type CERT | Out-Null
}} finally {{ Remove-Item ""Cert:\LocalMachine\My\$($c.Thumbprint)"" -DeleteKey }}
";
        var (code, output) = Shell.Run("powershell.exe",
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " +
            Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)));
        if (code != 0 || !File.Exists(cerPath)) throw new InvalidOperationException("signing the driver catalog failed: " + output.Trim());
        var cert = X509CertificateLoader.LoadCertificateFromFile(cerPath);
        log($"driver catalog signed, certificate {cert.Thumbprint} (private key deleted)");
        return cert;
    }

    static string Q(string s) => s.Replace("'", "''");   // PowerShell single-quoted literal

    public static void BuildCatalog(string dir, string inf, string cat)
    {
        string cdf = Path.Combine(dir, "id14.cdf");
        File.Delete(Path.Combine(dir, cat));
        File.WriteAllText(cdf,
            "[CatalogHeader]\r\n" +
            $"Name={cat}\r\n" +
            $"ResultDir={dir}\r\n" +
            "PublicVersion=0x0000001\r\n" +
            "EncodingType=0x00010001\r\n" +
            "CATATTR1=0x10010001:OSAttr:2:10.0\r\n" +
            "\r\n[CatalogFiles]\r\n" +
            $"<hash>{inf}={Path.Combine(dir, inf)}\r\n" +
            $"<hash>{inf}ATTR1=0x10010001:OSAttr:2:10.0\r\n",
            System.Text.Encoding.ASCII);
        var errors = new List<string>();
        CdfError cb = (area, code, line) => errors.Add($"CDF error {area:X}/{code:X}: {line}");
        IntPtr h = CryptCATCDFOpen(cdf, cb);
        if (h == IntPtr.Zero) throw new InvalidOperationException($"CryptCATCDFOpen failed ({Marshal.GetLastWin32Error()}) {string.Join("; ", errors)}");
        try
        {
            IntPtr tag = IntPtr.Zero, member = IntPtr.Zero;
            while ((tag = CryptCATCDFEnumMembersByCDFTagEx(h, tag, cb, ref member, true, IntPtr.Zero)) != IntPtr.Zero)
            {
                IntPtr attr = IntPtr.Zero;
                while ((attr = CryptCATCDFEnumAttributesWithCDFTag(h, tag, member, attr, cb)) != IntPtr.Zero) { }
            }
        }
        finally
        {
            if (!CryptCATCDFClose(h)) errors.Add($"CryptCATCDFClose failed ({Marshal.GetLastWin32Error()})");
            GC.KeepAlive(cb);
            File.Delete(cdf);
        }
        if (errors.Count > 0 || !File.Exists(Path.Combine(dir, cat)))
            throw new InvalidOperationException("building the driver catalog failed: " + string.Join("; ", errors));
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    delegate void CdfError(uint area, uint localError, string line);

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CryptCATCDFOpen(string path, CdfError cb);
    [DllImport("wintrust.dll", SetLastError = true)]
    static extern IntPtr CryptCATCDFEnumMembersByCDFTagEx(IntPtr cdf, IntPtr prevTag, CdfError cb, ref IntPtr member, bool continueOnError, IntPtr reserved);
    [DllImport("wintrust.dll", SetLastError = true)]
    static extern IntPtr CryptCATCDFEnumAttributesWithCDFTag(IntPtr cdf, IntPtr memberTag, IntPtr member, IntPtr prevAttr, CdfError cb);
    [DllImport("wintrust.dll", SetLastError = true)]
    static extern bool CryptCATCDFClose(IntPtr cdf);
}
