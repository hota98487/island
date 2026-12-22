using System.Security.Cryptography;
using Island.Core.Updates;

// Утилита разработчика. Команды:
//   init-update           — создать пару ключей для подписи обновлений (закрытый кладётся в tools/license/update-private.key)
//   sign <файл> <версия>  — подписать пакет обновления; подпись кладётся рядом в <файл>.sig
//
// Закрытый ключ обновлений в CI передаётся переменной ISLAND_UPDATE_KEY вместо файла.

var repoRoot = FindRepoRoot(AppContext.BaseDirectory)
    ?? FindRepoRoot(Environment.CurrentDirectory);
var keyFolder = repoRoot is not null
    ? Path.Combine(repoRoot, "tools", "license")
    : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "license"));
var updatePrivatePath = Path.Combine(keyFolder, "update-private.key");

switch (args.FirstOrDefault())
{
    case "init-update":
        if (File.Exists(updatePrivatePath) && !args.Contains("--force"))
        {
            Console.Error.WriteLine($"Ключ обновлений уже есть: {updatePrivatePath}. Добавьте --force, чтобы заменить его (уже установленные копии перестанут принимать обновления).");
            return 1;
        }

        Directory.CreateDirectory(keyFolder);
        var (updateSecret, updateOpen) = UpdateSignature.CreateKeyPair();
        File.WriteAllText(updatePrivatePath, updateSecret);
        File.WriteAllText(Path.Combine(keyFolder, "update-public.key"), updateOpen);
        Console.WriteLine("Открытый ключ обновлений (вставьте в UpdateSignature.PublicKey):");
        Console.WriteLine(updateOpen);
        return 0;

    case "sign":
        if (args.Length < 3 || !File.Exists(args[1]) || !UpdateSignature.TryVersion(args[2], out var version))
        {
            Console.Error.WriteLine("Нужны файл пакета и версия: sign Island-x64.zip v2.1.0");
            return 1;
        }

        var updateKey = Environment.GetEnvironmentVariable("ISLAND_UPDATE_KEY");
        if (string.IsNullOrWhiteSpace(updateKey) && File.Exists(updatePrivatePath))
            updateKey = File.ReadAllText(updatePrivatePath);
        if (string.IsNullOrWhiteSpace(updateKey))
        {
            Console.Error.WriteLine("Нет закрытого ключа обновлений: задайте ISLAND_UPDATE_KEY или выполните init-update.");
            return 1;
        }

        string hash;
        using (var stream = File.OpenRead(args[1]))
            hash = Convert.ToHexString(SHA256.HashData(stream));

        string? signature = null;
        try
        {
            signature = UpdateSignature.Sign(updateKey.Trim(), version, hash);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            Console.Error.WriteLine("Закрытый ключ обновлений не читается: нужен PKCS#8 в Base64, как в update-private.key.");
            return 2;
        }

        // Подпись, которую не примет уже выпущенное приложение, бесполезна: лучше остановить выпуск.
        if (!UpdateSignature.Verify(version, hash, signature))
        {
            Console.Error.WriteLine("Закрытый ключ не подходит к открытому ключу, зашитому в приложение (UpdateSignature.PublicKey).");
            return 2;
        }

        File.WriteAllText(args[1] + ".sig", signature);
        Console.WriteLine($"Версия {version}, SHA-256 {hash}");
        Console.WriteLine($"Подпись записана в {args[1]}.sig");
        return 0;

    default:
        Console.WriteLine("Команды: init-update | sign <файл> <версия>");
        return 1;
}

static string? FindRepoRoot(string start)
{
    var dir = new DirectoryInfo(Path.GetFullPath(start));
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "Island.slnx")))
            return dir.FullName;
        dir = dir.Parent;
    }

    return null;
}
