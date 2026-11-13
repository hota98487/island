using System.Diagnostics;

namespace Island.Platform.Agents;

/// <summary>
/// Статус Claude Code и Codex: живой процесс и текст из %AppData%\Island\agent-status.txt,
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

        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Island", "agent-status.txt");
        if (File.Exists(file))
        {
            var text = File.ReadLines(file).LastOrDefault();
            if (!string.IsNullOrWhiteSpace(text))
                lines.Add(text);
        }

        return lines.Count == 0 ? "Claude Code и Codex не запущены." : string.Join(Environment.NewLine, lines.Distinct());
    }
}
