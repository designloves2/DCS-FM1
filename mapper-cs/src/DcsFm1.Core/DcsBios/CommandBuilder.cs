using System.Text;

namespace DcsFm1.Core.DcsBios;

public sealed class CommandException(string message) : Exception(message);

/// <summary>
/// Builds a DCS-BIOS command datagram, validated against what the control really declares
/// (nothing is guessed). Port of dcsbios/transport.py build_command.
/// </summary>
public static class CommandBuilder
{
    public static byte[] Build(Control c, string iface, long arg)
    {
        string text;
        switch (iface)
        {
            case "set_state":
            {
                var spec = Find(c, iface);
                if (arg < 0 || arg > (spec.MaxValue ?? 0)) throw new CommandException($"set_state value out of range 0..{spec.MaxValue}: {arg}");
                text = arg.ToString();
                break;
            }
            case "variable_step":
            {
                var spec = Find(c, iface);
                if (Math.Abs(arg) > (spec.MaxValue ?? 0)) throw new CommandException($"variable_step |{arg}| > {spec.MaxValue}");
                text = (arg >= 0 ? "+" : "-") + Math.Abs(arg);
                break;
            }
            case "action":
            case "fixed_step":
                throw new CommandException($"{iface} needs a text argument");
            default:
                Find(c, iface);
                throw new CommandException($"unsupported interface '{iface}'");
        }
        return Finish(c, text);
    }

    public static byte[] Build(Control c, string iface, string arg)
    {
        string text;
        switch (iface)
        {
            case "action":
            {
                var spec = c.Inputs.FirstOrDefault(i => i.Interface == "action" && i.Argument == arg)
                           ?? throw new CommandException($"{c.Identifier} has no 'action' input with argument '{arg}'");
                text = spec.Argument!;
                break;
            }
            case "fixed_step":
                Find(c, iface);
                if (arg is not ("INC" or "DEC")) throw new CommandException("fixed_step argument must be INC or DEC");
                text = arg;
                break;
            case "set_state":
            case "variable_step":
                Find(c, iface);
                throw new CommandException($"{iface} needs an integer");
            default:
                Find(c, iface);
                throw new CommandException($"unsupported interface '{iface}'");
        }
        return Finish(c, text);
    }

    private static InputSpec Find(Control c, string iface) =>
        c.Inputs.FirstOrDefault(i => i.Interface == iface) ?? throw new CommandException($"{c.Identifier} has no '{iface}' input");

    private static byte[] Finish(Control c, string text)
    {
        if (text.Contains('\r') || text.Contains('\n')) throw new CommandException("argument contains newline");
        return Encoding.ASCII.GetBytes($"{c.Identifier} {text}\n");
    }
}
