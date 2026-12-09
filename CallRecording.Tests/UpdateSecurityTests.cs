using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using CallRecording.Services;
using Xunit;

namespace CallRecording.Tests;

/// <summary>更新包校验/暂存/回滚：哈希不匹配、签名不匹配、路径穿越都必须被拒绝。</summary>
public class UpdateSecurityTests : IDisposable
{
    private readonly string _directory;

    public UpdateSecurityTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "CallRecording.Update", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public void VerifySha256_MatchesKnownHash()
    {
        string file = Path.Combine(_directory, "a.bin");
        File.WriteAllText(file, "hello");

        Assert.True(UpdateSecurity.VerifySha256(
            file,
            "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824",
            out _));

        Assert.False(UpdateSecurity.VerifySha256(file, new string('0', 64), out string error));
        Assert.Contains("不匹配", error);
    }

    [Fact]
    public void VerifySignature_RsaRoundTrip()
    {
        using var rsa = RSA.Create(2048);
        byte[] payload = Encoding.UTF8.GetBytes("version=1.0.0;sha256=abc");
        byte[] signature = rsa.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        string publicKey = rsa.ExportSubjectPublicKeyInfoPem();

        Assert.True(UpdateSecurity.VerifySignature(
            payload, Convert.ToBase64String(signature), publicKey, out _));

        payload[0] ^= 0xFF;
        Assert.False(UpdateSecurity.VerifySignature(
            payload, Convert.ToBase64String(signature), publicKey, out _));
    }

    [Fact]
    public void VerifySignature_WithoutPublicKey_Fails()
    {
        Assert.False(UpdateSecurity.VerifySignature(
            Array.Empty<byte>(), Convert.ToBase64String(new byte[16]), "", out string error));
        Assert.Contains("公钥", error);
    }

    [Fact]
    public void TryStageVerifiedZip_RejectsTamperedHash()
    {
        string zip = CreateZip("payload.txt", "hello");
        string staging = Path.Combine(_directory, "staging");

        Assert.False(UpdateSecurity.TryStageVerifiedZip(
            zip, new string('0', 64), staging, out _, out string error));
        Assert.Contains("不匹配", error);
        Assert.False(Directory.Exists(staging) && Directory.GetDirectories(staging).Length > 0);
    }

    [Fact]
    public void TryStageVerifiedZip_AndRollback()
    {
        string staging = Path.Combine(_directory, "staging");

        string zip1 = CreateZip("v1.txt", "v1");
        string hash1 = Sha256(zip1);
        Assert.True(UpdateSecurity.TryStageVerifiedZip(zip1, hash1, staging, out string staged1, out _));
        Assert.True(File.Exists(Path.Combine(staged1, "v1.txt")));

        string zip2 = CreateZip("v2.txt", "v2");
        string hash2 = Sha256(zip2);
        Assert.True(UpdateSecurity.TryStageVerifiedZip(zip2, hash2, staging, out string staged2, out _));
        Assert.NotEqual(staged1, staged2);

        Assert.True(UpdateSecurity.Rollback(staging, out _));
        Assert.Equal(staged1, File.ReadAllText(Path.Combine(staging, "current.txt")).Trim());
        Assert.False(Directory.Exists(staged2));
    }

    private string CreateZip(string name, string content)
    {
        string zipPath = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".zip");
        using ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        ZipArchiveEntry entry = archive.CreateEntry(name);
        using StreamWriter writer = new(entry.Open());
        writer.Write(content);
        return zipPath;
    }

    private static string Sha256(string path)
    {
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
        }
    }
}
