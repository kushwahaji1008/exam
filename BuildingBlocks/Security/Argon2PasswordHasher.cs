using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace ExamPlatform.BuildingBlocks.Security;

/// <summary>
/// OWASP-compliant Argon2id password hasher formatted in standard PHC notation
/// (<c>$argon2id$v=19$m=19456,t=2,p=2$salt$hash</c>).
/// </summary>
public static class Argon2PasswordHasher
{
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const int MemorySizeKb = 19_456; // 19 MiB OWASP baseline
    private const int Iterations = 2;
    private const int Parallelism = 2;

    public static bool IsArgon2idHash(string? encodedHash) =>
        !string.IsNullOrWhiteSpace(encodedHash) &&
        encodedHash.StartsWith("$argon2id$", StringComparison.Ordinal);

    public static string HashPassword(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = ComputeDigest(password, salt, MemorySizeKb, Iterations, Parallelism, HashBytes);

        return $"$argon2id$v=19$m={MemorySizeKb},t={Iterations},p={Parallelism}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string password, string? encodedHash, out bool needsRehash)
    {
        needsRehash = false;
        if (string.IsNullOrEmpty(password) || !IsArgon2idHash(encodedHash))
            return false;

        try
        {
            var parts = encodedHash!.Split('$', StringSplitOptions.RemoveEmptyEntries);
            // Expected parts: ["argon2id", "v=19", "m=...,t=...,p=...", "<salt>", "<hash>"]
            if (parts.Length != 5 || !string.Equals(parts[0], "argon2id", StringComparison.Ordinal))
                return false;

            int mem = MemorySizeKb, iter = Iterations, par = Parallelism;
            foreach (var kv in parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = kv.IndexOf('=');
                if (eq <= 0) continue;
                var key = kv[..eq];
                if (!int.TryParse(kv[(eq + 1)..], out var val)) continue;
                switch (key)
                {
                    case "m": mem = val; break;
                    case "t": iter = val; break;
                    case "p": par = val; break;
                }
            }

            if (mem < 4096 || mem > 262_144 || iter < 1 || iter > 16 || par < 1 || par > 16)
                return false;

            var salt = Convert.FromBase64String(parts[3]);
            var expected = Convert.FromBase64String(parts[4]);
            if (salt.Length < 8 || expected.Length < 16)
                return false;

            var actual = ComputeDigest(password, salt, mem, iter, par, expected.Length);
            var ok = CryptographicOperations.FixedTimeEquals(actual, expected);
            if (ok && (mem < MemorySizeKb || iter < Iterations))
                needsRehash = true;

            return ok;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] ComputeDigest(
        string password,
        byte[] salt,
        int memoryKb,
        int iterations,
        int parallelism,
        int hashLength)
    {
        using var argon2 = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            MemorySize = memoryKb,
            Iterations = iterations,
            DegreeOfParallelism = parallelism
        };
        return argon2.GetBytes(hashLength);
    }
}
