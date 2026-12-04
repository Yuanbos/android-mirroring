using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AndroidMirroring.Desktop;

internal sealed record ApiCertificateInfo(string Thumbprint, string Name, DateTimeOffset ExpiresAt, bool IsTrusted,
    bool MatchesHost, bool CanTrust, string Addresses, string StoreLabel);

internal static class ApiCertificates
{
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";
    private const string GeneratedStoreName = "AndroidMirroringGenerated";
    private const string GeneratedSubject = "CN=同屏控制台本机证书";
    private const X509KeyStorageFlags PersistUserKey = X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet;
    private static readonly StoreLocation[] Locations = [StoreLocation.CurrentUser, StoreLocation.LocalMachine];

    internal static IReadOnlyList<ApiCertificateInfo> Find(string? host = null)
    {
        var target = NormalizeHost(host);
        var matches = new Dictionary<string, ApiCertificateInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var location in Locations)
        {
            foreach (var certificate in ReadStore(StoreName.My.ToString(), location))
            {
                using (certificate)
                {
                    if (!matches.ContainsKey(certificate.Thumbprint) && IsUsable(certificate))
                    {
                        try
                        {
                            matches.Add(certificate.Thumbprint, Describe(certificate, target, location));
                        }
                        catch (CryptographicException)
                        {
                            // 单个证书损坏时继续展示其他可用证书。
                        }
                    }
                }
            }
        }

        return matches.Values.OrderByDescending(item => item.MatchesHost).ThenByDescending(item => item.CanTrust)
            .ThenByDescending(item => item.IsTrusted).ThenByDescending(item => item.ExpiresAt).ToArray();
    }

    internal static X509Certificate2 Load(string thumbprint, string? host = null)
    {
        var clean = string.Concat(thumbprint.Where(character => !char.IsWhiteSpace(character)));
        if (clean.Length != 40 || !clean.All(char.IsAsciiHexDigit))
            throw new ArgumentException("请输入 Windows 证书的 40 位十六进制指纹。");

        var target = NormalizeHost(host);
        bool hostMismatch = false;
        foreach (var location in Locations)
        {
            X509Certificate2? selected = null;
            foreach (var certificate in ReadStore(StoreName.My.ToString(), location))
            {
                if (selected == null && certificate.Thumbprint.Equals(clean, StringComparison.OrdinalIgnoreCase) &&
                    IsUsable(certificate))
                {
                    try
                    {
                        if (MatchesHost(certificate, target))
                        {
                            selected = certificate;
                            continue;
                        }
                        hostMismatch = true;
                    }
                    catch (CryptographicException)
                    {
                        // 损坏的同名证书不应阻止从另一个证书库读取有效副本。
                    }
                }
                certificate.Dispose();
            }
            if (selected != null)
                return selected;
        }

        throw new InvalidOperationException(hostMismatch
            ? $"证书的 SAN 未包含访问地址 {target}。"
            : "未找到有效、包含可用私钥且允许服务器身份验证的 HTTPS 证书。");
    }

    internal static string? NormalizeHost(string? host)
    {
        var value = host?.Trim();
        if (string.IsNullOrEmpty(value))
            return null;

        bool bracketed = value[0] == '[' && value[^1] == ']' && value.Length > 2;
        if (bracketed)
            value = value[1..^1];
        if (IPAddress.TryParse(value, out var address))
        {
            var checkedAddress = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            bool ipv4 = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
            if ((!bracketed || !ipv4) && !checkedAddress.Equals(IPAddress.Any) &&
                !checkedAddress.Equals(IPAddress.IPv6Any) && !checkedAddress.IsIPv6Multicast &&
                (checkedAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                    ? checkedAddress.GetAddressBytes()[0] < 224 : checkedAddress.ScopeId == 0) &&
                (ipv4 ? value == address.ToString() : address.ScopeId == 0))
                return address.ToString();
        }
        else if (!bracketed)
        {
            try
            {
                var dns = new IdnMapping().GetAscii(value.EndsWith('.') ? value[..^1] : value);
                if (dns.Length <= 253 && Uri.CheckHostName(dns) == UriHostNameType.Dns &&
                    dns.Split('.').All(label => label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-' &&
                        label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-')))
                    return dns.ToLowerInvariant();
            }
            catch (ArgumentException)
            {
            }
        }

        throw new ArgumentException("请填写明确的访问 IP 或域名，例如 localhost 或 192.168.1.10，无需协议和端口。");
    }

    internal static X509Certificate2 CreateServerCertificate(string? host)
    {
        var target = NormalizeHost(host);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(GeneratedSubject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var alternativeNames = new SubjectAlternativeNameBuilder();
        alternativeNames.AddDnsName("localhost");
        alternativeNames.AddIpAddress(IPAddress.Loopback);
        alternativeNames.AddIpAddress(IPAddress.IPv6Loopback);
        if (target is not (null or "localhost" or "127.0.0.1" or "::1"))
        {
            if (IPAddress.TryParse(target, out var address))
                alternativeNames.AddIpAddress(address);
            else
                alternativeNames.AddDnsName(target);
        }
        request.CertificateExtensions.Add(alternativeNames.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(ServerAuthenticationOid) }, true));
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
    }

    internal static ApiCertificateInfo Generate(string? host)
    {
        var target = NormalizeHost(host);
        using var created = CreateServerCertificate(target);
        using var certificate = PersistPrivateKey(created);
        certificate.FriendlyName = "同屏控制台 · 本机证书";

        // 仅记录本程序生成的公共证书，以免手动导入的外部证书被误加为信任锚。
        using var generated = OpenUserStore(GeneratedStoreName);
        using var publicCertificate = X509CertificateLoader.LoadCertificate(certificate.RawData);
        generated.Add(publicCertificate);
        try
        {
            using var personal = OpenUserStore(StoreName.My.ToString());
            personal.Add(certificate);
        }
        catch
        {
            generated.Remove(publicCertificate);
            throw;
        }
        return Describe(certificate, target, StoreLocation.CurrentUser);
    }

    internal static ApiCertificateInfo Import(string path, string password, string? host)
    {
        var target = NormalizeHost(host);
        X509Certificate2Collection imported;
        try
        {
            imported = X509CertificateLoader.LoadPkcs12CollectionFromFile(path, password,
                X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
        }
        catch (CryptographicException error)
        {
            throw new InvalidOperationException("无法读取 PFX 证书，请检查文件格式和密码。", error);
        }

        try
        {
            var privateCertificates = imported.Cast<X509Certificate2>().Where(item => item.HasPrivateKey).ToArray();
            if (privateCertificates is not [var selected] || !IsUsable(selected))
                throw new InvalidOperationException("PFX 须包含一张有效、带私钥且允许服务器身份验证的证书。");
            if (!MatchesHost(selected, target))
                throw new InvalidOperationException($"PFX 证书的 SAN 未包含访问地址 {target}。");

            using var certificate = PersistPrivateKey(selected);
            if (!string.IsNullOrWhiteSpace(selected.FriendlyName))
                certificate.FriendlyName = selected.FriendlyName;
            StoreIntermediates(selected, imported);
            using var personal = OpenUserStore(StoreName.My.ToString());
            personal.Add(certificate);
            return Describe(certificate, target, StoreLocation.CurrentUser);
        }
        finally
        {
            foreach (X509Certificate2 certificate in imported)
                certificate.Dispose();
        }
    }

    internal static ApiCertificateInfo Trust(string thumbprint)
    {
        using var certificate = Load(thumbprint);
        if (!WasGenerated(certificate))
            throw new InvalidOperationException("仅可在这里信任同屏控制台生成的本机证书。请按签发方提供的流程配置其他证书的信任。");

        using var trusted = OpenUserStore(StoreName.Root.ToString());
        using var publicCertificate = X509CertificateLoader.LoadCertificate(certificate.RawData);
        trusted.Add(publicCertificate);
        return Describe(certificate, null, StoreLocation.CurrentUser);
    }

    internal static void ExportPublic(string thumbprint, string path)
    {
        using var certificate = Load(thumbprint);
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".cer":
                File.WriteAllBytes(path, certificate.RawData);
                break;
            case ".pem":
                File.WriteAllText(path, certificate.ExportCertificatePem());
                break;
            default:
                throw new ArgumentException("公共证书支持导出为 .cer 或 .pem 文件。");
        }
    }

    private static bool IsUsable(X509Certificate2 certificate)
    {
        try
        {
            var now = DateTime.Now;
            if (!certificate.HasPrivateKey || now < certificate.NotBefore || now > certificate.NotAfter ||
                IsCertificateAuthority(certificate))
                return false;
            if (certificate.Extensions["2.5.29.37"] is { } usage &&
                !new X509EnhancedKeyUsageExtension(usage, usage.Critical).EnhancedKeyUsages.Cast<Oid>()
                    .Any(oid => oid.Value == ServerAuthenticationOid))
                return false;
            if (certificate.Extensions["2.5.29.15"] is { } keyUsage &&
                (new X509KeyUsageExtension(keyUsage, keyUsage.Critical).KeyUsages &
                    (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment)) == 0)
                return false;
            using var key = (AsymmetricAlgorithm?)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey();
            return key != null;
        }
        catch (Exception error) when (error is CryptographicException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsCertificateAuthority(X509Certificate2 certificate) => certificate.Extensions["2.5.29.19"] is { } constraints &&
        new X509BasicConstraintsExtension(constraints, constraints.Critical).CertificateAuthority;

    private static bool MatchesHost(X509Certificate2 certificate, string? host) => host == null ||
        certificate.MatchesHostname(host, allowWildcards: true, allowCommonName: false);

    private static ApiCertificateInfo Describe(X509Certificate2 certificate, string? host, StoreLocation location)
    {
        var name = string.IsNullOrWhiteSpace(certificate.FriendlyName)
            ? certificate.GetNameInfo(X509NameType.SimpleName, false) : certificate.FriendlyName;
        if (string.IsNullOrWhiteSpace(name))
            name = certificate.Thumbprint;

        using var chain = new X509Chain(useMachineContext: false);
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthenticationOid));
        var names = certificate.Extensions["2.5.29.17"] is { } extension
            ? new X509SubjectAlternativeNameExtension(extension.RawData, extension.Critical) : null;
        var addresses = names == null ? "未配置 SAN" :
            string.Join(" · ", names.EnumerateDnsNames().Concat(names.EnumerateIPAddresses().Select(address => address.ToString())));
        return new ApiCertificateInfo(certificate.Thumbprint, name, certificate.NotAfter, chain.Build(certificate),
            MatchesHost(certificate, host), WasGenerated(certificate), addresses.Length == 0 ? "未配置 SAN" : addresses,
            location == StoreLocation.CurrentUser ? "当前用户" : "本机");
    }

    private static bool WasGenerated(X509Certificate2 certificate)
    {
        if (!certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData) ||
            IsCertificateAuthority(certificate))
            return false;
        bool matched = false;
        foreach (var generated in ReadStore(GeneratedStoreName, StoreLocation.CurrentUser))
        {
            using (generated)
                matched |= !generated.HasPrivateKey && generated.RawData.AsSpan().SequenceEqual(certificate.RawData);
        }
        return matched;
    }

    private static X509Certificate2 PersistPrivateKey(X509Certificate2 certificate)
    {
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var data = certificate.Export(X509ContentType.Pkcs12, password);
        try
        {
            return X509CertificateLoader.LoadPkcs12(data, password, PersistUserKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    private static void StoreIntermediates(X509Certificate2 server, X509Certificate2Collection imported)
    {
        if (imported.Count < 2)
            return;

        // 只添加与服务器证书相连的中间证书。信任根由 Windows 和调用方已有的策略决定。
        using var chain = new X509Chain(useMachineContext: false);
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
        chain.ChainPolicy.ExtraStore.AddRange(imported);
        if (!chain.Build(server))
            return;

        var intermediates = chain.ChainElements.Cast<X509ChainElement>().Skip(1).Select(element => element.Certificate)
            .Where(item => IsCertificateAuthority(item) &&
                !item.SubjectName.RawData.AsSpan().SequenceEqual(item.IssuerName.RawData)).ToArray();
        if (intermediates.Length == 0)
            return;
        using var authorities = OpenUserStore("CA");
        foreach (var intermediate in intermediates)
        {
            using var publicCertificate = X509CertificateLoader.LoadCertificate(intermediate.RawData);
            authorities.Add(publicCertificate);
        }
    }

    private static X509Certificate2Collection ReadStore(string name, StoreLocation location)
    {
        using var store = new X509Store(name, location);
        try
        {
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            return store.Certificates;
        }
        catch (Exception error) when (error is CryptographicException or UnauthorizedAccessException)
        {
            return new X509Certificate2Collection();
        }
    }

    private static X509Store OpenUserStore(string name)
    {
        var store = new X509Store(name, StoreLocation.CurrentUser);
        try
        {
            store.Open(OpenFlags.ReadWrite);
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }
}
