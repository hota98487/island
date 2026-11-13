using Island.Core.Licensing;

// Утилита разработчика. Команды:
//   init                      — создать пару ключей (закрытый кладётся в tools/license/private.key)
//   issue "Имя" [дней]        — выпустить ключ; без числа дней ключ бессрочный
//   check <ключ>              — проверить ключ открытым ключом, зашитым в приложение

var keyFolder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "license");
keyFolder = Path.GetFullPath(keyFolder);
var privatePath = Path.Combine(keyFolder, "private.key");

switch (args.FirstOrDefault())
{
    case "init":
        if (File.Exists(privatePath) && !args.Contains("--force"))
        {
            Console.Error.WriteLine($"Закрытый ключ уже есть: {privatePath}. Добавьте --force, чтобы заменить его (старые ключи перестанут подходить).");
            return 1;
        }

        Directory.CreateDirectory(keyFolder);
        var (secret, open) = LicenseKey.CreateKeyPair();
        File.WriteAllText(privatePath, secret);
        File.WriteAllText(Path.Combine(keyFolder, "public.key"), open);
        Console.WriteLine("Открытый ключ (вставьте в LicenseKey.PublicKey):");
        Console.WriteLine(open);
        return 0;

    case "issue":
        if (args.Length < 2 || !File.Exists(privatePath))
        {
            Console.Error.WriteLine("Нужно имя владельца и закрытый ключ (сначала выполните init).");
            return 1;
        }

        DateTime? until = args.Length > 2 && int.TryParse(args[2], out var days) ? DateTime.UtcNow.Date.AddDays(days) : null;
        Console.WriteLine(LicenseKey.Issue(File.ReadAllText(privatePath).Trim(), args[1], until));
        return 0;

    case "check":
        if (args.Length < 2)
            return 1;
        var ok = LicenseKey.TryRead(args[1], out var payload);
        Console.WriteLine(ok ? $"Ключ действителен: {payload.Owner}, до {(payload.ValidUntil?.ToString("dd.MM.yyyy") ?? "бессрочно")}" : "Ключ не подходит.");
        return ok ? 0 : 2;

    default:
        Console.WriteLine("Команды: init | issue \"Имя\" [дней] | check <ключ>");
        return 1;
}
