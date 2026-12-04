using System.Text;

namespace AndroidMirroring.Desktop;

public sealed class AdbCommandRunner(AdbClient adb)
{
    private static readonly HashSet<string> DeviceCommands = new(StringComparer.Ordinal)
    {
        "shell", "install", "install-multiple", "uninstall", "push", "pull", "reboot", "get-state",
        "get-serialno", "logcat"
    };

    public async Task<OperationOutcome> ExecuteAsync(DeviceLink link, string command, CancellationToken cancellationToken)
    {
        var arguments = Parse(command);
        try
        {
            var result = await adb.RunForDeviceAsync(link, arguments, cancellationToken).ConfigureAwait(false);
            return new(result.ExitCode == 0 ? OperationStatus.Succeeded :
                AdbClient.IsUncertainDeviceResult(result) ? OperationStatus.Unknown : OperationStatus.Failed,
                string.Join("\n", new[] { result.Output.Trim(), result.Error.Trim() }.Where(value => value.Length > 0)),
                result.ExitCode);
        }
        catch (DeviceCommandInterruptedException error)
        {
            return new(OperationStatus.Unknown, error.Message);
        }
    }

    internal static IReadOnlyList<string> Parse(string command)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        var parts = new List<string>();
        var argument = new StringBuilder();
        char quote = '\0';
        var hasArgument = false;
        for (var index = 0; index < command.Length; index++)
        {
            var character = command[index];
            if (character is '\r' or '\n' or '\0')
                throw new ArgumentException("每条 ADB 命令只能输入一行。");
            if (character == '\\' && index + 1 < command.Length &&
                (command[index + 1] == quote && quote != '\0' ||
                 quote == '\0' && command[index + 1] is '\'' or '"'))
            {
                argument.Append(command[++index]);
                hasArgument = true;
                continue;
            }
            if (quote == '\0' && character is '\'' or '"')
            {
                quote = character;
                hasArgument = true;
                continue;
            }
            if (character == quote)
            {
                quote = '\0';
                continue;
            }
            if (quote == '\0' && char.IsWhiteSpace(character))
            {
                if (hasArgument)
                {
                    parts.Add(argument.ToString());
                    argument.Clear();
                    hasArgument = false;
                }
                continue;
            }
            argument.Append(character);
            hasArgument = true;
        }
        if (quote != '\0')
            throw new ArgumentException("ADB 命令中的引号没有闭合。");
        if (hasArgument)
            parts.Add(argument.ToString());
        if (parts.Count > 0 && parts[0] is "adb" or "adb.exe")
            parts.RemoveAt(0);
        if (parts.Count == 0 || !DeviceCommands.Contains(parts[0]))
            throw new ArgumentException("请使用面向单台设备的命令，例如 shell getprop ro.product.model。");
        return parts;
    }
}
