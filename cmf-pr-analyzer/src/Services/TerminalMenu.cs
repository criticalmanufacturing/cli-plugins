namespace Cmf.Cli.Plugin.PrAnalyzer.Services;

public static class TerminalMenu
{
    public static string[] ReadSelection(TextReader input, TextWriter output)
    {
        output.WriteLine("CMF code review");
        output.WriteLine("1. Static analysis (changed files)");
        output.WriteLine("2. AI review (Git changes)");
        output.WriteLine("3. Both (Git changes)");
        output.WriteLine("4. Static analysis (all discovered files)");
        output.WriteLine("0. Exit");

        while (true)
        {
            output.Write("Select [1]: ");
            switch (input.ReadLine()?.Trim())
            {
                case "":
                case "1":
                    return ["analyze", "--run-roslyn"];
                case "2":
                    return ["analyze", "--run-ai", "--ai-local"];
                case "3":
                    return ["analyze", "--run-roslyn", "--run-ai", "--ai-local"];
                case "4":
                    return ["analyze", "--run-roslyn", "--all-files"];
                case null:
                case "0":
                    return [];
                default:
                    output.WriteLine("Choose 1, 2, 3, 4 or 0.");
                    break;
            }
        }
    }
}
