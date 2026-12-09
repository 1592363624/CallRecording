using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace CallRecording.Services;

/// <summary>
/// 更新包完整性校验与暂存/回滚原语。
/// 当前应用只提示新版本、由用户从 Release 页面手动安装，因此这里不自动执行任何下载包；
/// 但校验逻辑独立出来并测试，后续接回自动更新时必须先过这一层。
/// </summary>
public static class UpdateSecurity
{
    /// <summary>校验文件 SHA256。expectedHex 为空视为失败（不允许“没有哈希就通过”）。</summary>
    public static bool VerifySha256(string filePath, string expectedHex, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(expectedHex))
        {
            error = "更新清单缺少 SHA256";
            return false;
        }

        if (!File.Exists(filePath))
        {
            error = "更新包不存在";
            return false;
        }

        try
        {
            byte[] actual = SHA256.HashData(File.ReadAllBytes(filePath));
            byte[] expected = Convert.FromHexString(expectedHex.Trim());
            if (actual.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(actual, expected))
            {
                error = "更新包 SHA256 不匹配";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = "校验 SHA256 失败: " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 校验 RSA-SHA256 签名。publicKeyPem 为空时返回 false：没有公钥就不能声称“已验签”。
    /// </summary>
    public static bool VerifySignature(
        byte[] payload,
        string signatureBase64,
        string publicKeyPem,
        out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(signatureBase64))
        {
            error = "更新包缺少签名";
            return false;
        }

        if (string.IsNullOrWhiteSpace(publicKeyPem))
        {
            error = "未配置更新签名公钥";
            return false;
        }

        try
        {
            byte[] signature = Convert.FromBase64String(signatureBase64);
            using var rsa = RSA.Create();
            rsa.ImportFromPem(publicKeyPem);
            if (!rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            {
                error = "更新包签名不匹配";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = "校验签名失败: " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 校验并解压到版本化暂存目录；成功返回暂存目录并写 current.txt，失败不落任何文件。
    /// 解压前逐项检查目标路径，拒绝 ../ 路径穿越。
    /// </summary>
    public static bool TryStageVerifiedZip(
        string zipPath,
        string expectedSha256,
        string stagingRoot,
        out string stagedDirectory,
        out string error)
    {
        stagedDirectory = string.Empty;
        if (!VerifySha256(zipPath, expectedSha256, out error)) return false;

        try
        {
            Directory.CreateDirectory(stagingRoot);
            string target = Path.Combine(stagingRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
            Directory.CreateDirectory(target);
            string targetFull = Path.GetFullPath(target) + Path.DirectorySeparatorChar;

            using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    string destination = Path.GetFullPath(Path.Combine(target, entry.FullName));
                    if (!destination.StartsWith(targetFull, StringComparison.OrdinalIgnoreCase))
                    {
                        error = "更新包包含非法路径: " + entry.FullName;
                        TryDeleteDirectory(target);
                        return false;
                    }

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(destination);
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, overwrite: true);
                }
            }

            string currentMarker = Path.Combine(stagingRoot, "current.txt");
            string previousMarker = Path.Combine(stagingRoot, "previous.txt");
            if (File.Exists(currentMarker))
            {
                File.Copy(currentMarker, previousMarker, overwrite: true);
            }

            File.WriteAllText(currentMarker, target, Encoding.UTF8);
            stagedDirectory = target;
            return true;
        }
        catch (Exception ex)
        {
            error = "暂存更新包失败: " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 回滚到上一个暂存版本：删除当前目录，把 current.txt 指回 previous.txt。
    /// 没有上一版本时返回 false，调用方应保持当前版本不动。
    /// </summary>
    public static bool Rollback(string stagingRoot, out string error)
    {
        error = string.Empty;
        string currentMarker = Path.Combine(stagingRoot, "current.txt");
        string previousMarker = Path.Combine(stagingRoot, "previous.txt");

        try
        {
            if (!File.Exists(previousMarker))
            {
                error = "没有可回滚的上一版本";
                return false;
            }

            string previous = File.ReadAllText(previousMarker).Trim();
            if (string.IsNullOrWhiteSpace(previous) || !Directory.Exists(previous))
            {
                error = "上一版本目录不存在";
                return false;
            }

            if (File.Exists(currentMarker))
            {
                string current = File.ReadAllText(currentMarker).Trim();
                if (!string.IsNullOrWhiteSpace(current)) TryDeleteDirectory(current);
            }

            File.WriteAllText(currentMarker, previous, Encoding.UTF8);
            File.Delete(previousMarker);
            return true;
        }
        catch (Exception ex)
        {
            error = "回滚失败: " + ex.Message;
            return false;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }
}
