using System.Text;
using System.Text.RegularExpressions;
using FastCSharp.Exceptions;
using FastCSharp.Publisher;
using FastCSharp.RabbitCommon;

namespace FastCSharp.RabbitPublisher.Common;

/// <summary>
/// A routing key with names in braces, such as order.{what}.{country}, to be replaced with the values that the code gives.
/// A routing key without names, or none at all, is also one, which only accepts no values.
/// </summary>
internal sealed partial class RoutingKeyTemplate
{
    /// <summary>The limit of the protocol, in UTF-8.</summary>
    private const int MaxBytes = 255;
    private readonly string destination;
    private readonly string? template;
    private readonly List<string> names = [];

    [GeneratedRegex(@"\{([^{}]*)\}")]
    private static partial Regex Names();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_-]*\z")]
    private static partial Regex ValidName();

    /// <exception cref="IncorrectInitializationException">The template is wrong, whatever the values are.</exception>
    public RoutingKeyTemplate(string destination, string? template)
    {
        this.destination = destination;
        this.template = template;
        if (template == null) return;

        foreach (Match match in Names().Matches(template))
        {
            var name = match.Groups[1].Value;
            if (!ValidName().IsMatch(name)) throw Wrong($"the name '{name}' must start with a letter or '_', and have only letters, digits, '_' and '-'");
            if (names.Contains(name)) throw Wrong($"the name '{name}' is repeated");
            names.Add(name);
        }
        if (Names().Replace(template, "").AsSpan().ContainsAny('{', '}')) throw Wrong("there is a brace without its pair");
    }

    public bool HasNames => names.Count > 0;

    /// <summary>
    /// Replaces the names with their values.
    /// </summary>
    /// <exception cref="ArgumentException">Tells everything that is wrong, and not only the first problem.</exception>
    public string? Build(Dictionary<string, string> values)
    {
        List<string> errors = [];
        foreach (var name in names)
        {
            if (!values.TryGetValue(name, out var value)) errors.Add($"'{name}' is missing: give its value to {nameof(IAsyncPublisher<object>.To)}, or publish with {nameof(IAsyncPublisher<object>.PublishWithRoutingAsync)}.");
            else if (Problem(value) is { } problem) errors.Add($"The value of '{name}'{problem}");
        }

        // The dictionary decides whether the letter case matters.
        foreach (var unknown in values.Keys.Where(key => !names.Contains(key, values.Comparer)))
        {
            errors.Add(HasNames 
                ? $"'{unknown}' isn't in the template. The names are: {string.Join(", ", names)}. The letter case matters."
                : $"'{unknown}' isn't expected, because the routing key has no names in braces.");
        }
        if (errors.Count > 0) throw Invalid(errors);

        if (!HasNames) return template;
        var key = Names().Replace(template!, match => values[match.Groups[1].Value]);
        var bytes = Encoding.UTF8.GetByteCount(key);
        return bytes <= MaxBytes ? key : throw Invalid([$"It would have {bytes} bytes, and the limit of the protocol is {MaxBytes}."]);
    }

    private static string? Problem(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return " is empty.";
        if (value.Contains('.')) return $", '{value}', has a dot, which would add a word to the routing key.";

        // They would be taken literally.
        if (value is "*" or "#") return $" is '{value}', which only works as a wildcard in the binding of a queue, and not when publishing.";
        return null;
    }

    private IncorrectInitializationException Wrong(string reason) => 
        new($"{nameof(RabbitConfig)}: The RoutingKey '{template}' of the destination '{destination}' is wrong: {reason}. Braces are only for names, such as order.{{country}}.");

    private ArgumentException Invalid(List<string> errors) =>
        new($"Could not build the routing key of the destination '{destination}', '{template}':{string.Concat(errors.Select(error => $"\n- {error}"))}");
}
