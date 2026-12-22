using System.Diagnostics;
using System.Text;
using Island.Core.Settings;

namespace Island.Platform.Agents;

/// <summary>
/// Статус Claude Code и Codex: живой процесс и текст из <c>agent-status.txt</c> в папке данных,
/// куда интеграция может дописывать последнюю строку.
/// </summary>
public sealed class AgentWatch
{
    public string Describe()
    {
        var lines = new List<string>();
        var names = new[] { "claude", "codex" };
        try
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var process in Process.GetProcesses())
            {
                string name;
                try
                {
                    name = process.ProcessName;
                }
                catch
                {
                    continue;
                }
                finally
                {
                    process.Dispose();
                }

                var agent = names.FirstOrDefault(token => name.Contains(token, StringComparison.OrdinalIgnoreCase));
                if (agent is not null)
                    counts[agent] = counts.GetValueOrDefault(agent) + 1;
            }

            // Одна строка на программу: у работающего агента десятки процессов, перечислять их незачем.
            foreach (var (agent, count) in counts)
                lines.Add($"{(agent == "claude" ? "Claude Code" : "Codex")} работает ({count} проц.)");
        }
        catch (Exception ex)
        {
            lines.Add(ex.Message);
        }

        var statusLine = ReadLastStatusLine();
        if (!string.IsNullOrWhiteSpace(statusLine))
            lines.Add(statusLine);

        return lines.Count == 0 ? "Claude Code и Codex не запущены." : string.Join(Environment.NewLine, lines.Distinct());
    }

    private static string? ReadLastStatusLine()
    {
        var file = Path.Combine(AppPaths.Data, "agent-status.txt");
        if (!File.Exists(file))
            return null;

        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? last = null;
            while (reader.ReadLine() is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    last = line.Trim();
            }

            return last;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
