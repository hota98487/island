using System.Security.Cryptography;

namespace Island.Core.Commands;

/// <summary>Случайные значения для командной строки: пароль и UUID.</summary>
public static class Generators
{
    public const int MinPassword = 6;
    public const int MaxPassword = 64;

    // Без похожих друг на друга знаков (l и I, O и 0, 1): пароль иногда перепечатывают руками.
    private const string Lower = "abcdefghijkmnopqrstuvwxyz";
    private const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string Digits = "23456789";
    private const string Marks = "!@#$%^&*-_=+?";

    /// <summary>
    /// Пароль из строчных и прописных букв, цифр и знаков: каждого вида хотя бы по одному.
    /// Случайность — системный криптографический генератор.
    /// </summary>
    public static string Password(int length)
    {
        length = Math.Clamp(length, MinPassword, MaxPassword);
        var sets = new[] { Lower, Upper, Digits, Marks };
        var all = string.Concat(sets);
        var result = new char[length];

        for (var i = 0; i < length; i++)
        {
            var source = i < sets.Length ? sets[i] : all;
            result[i] = source[RandomNumberGenerator.GetInt32(source.Length)];
        }

        // Первые четыре знака шли по одному из каждого набора — перемешиваем, чтобы порядок не выдавал этого.
        RandomNumberGenerator.Shuffle<char>(result);
        return new string(result);
    }

    public static string Uuid() => Guid.NewGuid().ToString();
}
