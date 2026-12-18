using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;

namespace Solovix.Core.Config;

/// <summary>
/// The checks the JSON schemas describe ([Range], [AllowedValues], [NotEmpty] on the documents),
/// run in code so a hand-edited file that breaks them is reported and not applied.
/// </summary>
public static class ConfigValidator
{
    public static IReadOnlyList<string> Validate(ConfigDocument doc)
    {
        var errors = new List<string>();
        Walk(doc, string.Empty, errors, clamp: false);
        if (string.IsNullOrWhiteSpace(doc.Gateway.Host)) errors.Add("gateway.host: must not be empty");
        CheckPorts(doc.Gateway.IgnorePorts, "gateway.ignore_ports", errors);
        return errors;
    }

    public static IReadOnlyList<string> Validate(EngineDocument doc)
    {
        var errors = new List<string>();
        Walk(doc, string.Empty, errors, clamp: false);
        if (string.IsNullOrWhiteSpace(doc.Host)) errors.Add("host: must not be empty");
        if (string.IsNullOrWhiteSpace(doc.Type)) errors.Add("type: must not be empty");
        return errors;
    }

    public static IReadOnlyList<string> Validate(PinsDocument doc)
    {
        var errors = new List<string>();
        for (var i = 0; i < doc.Pins.Count; i++)
        {
            Walk(doc.Pins[i], $"pins[{i}].", errors, clamp: false);
        }
        foreach (var dup in doc.Pins.GroupBy(p => p.Port).Where(g => g.Count() > 1))
        {
            errors.Add($"pins: port {dup.Key} is listed more than once");
        }
        return errors;
    }

    /// <summary>Pulls out-of-range numbers back into range so a saved file always validates.</summary>
    public static void Clamp(object doc) => Walk(doc, string.Empty, [], clamp: true);

    private static void CheckPorts(IEnumerable<int> ports, string name, List<string> errors)
    {
        foreach (var p in ports)
        {
            if (p is < 1 or > 65535) errors.Add($"{name}: {p} is not a port (1-65535)");
        }
    }

    /// <summary>Walks the document through its JSON metadata, so names in messages are the file's names.</summary>
    private static void Walk(object obj, string prefix, List<string> errors, bool clamp)
    {
        foreach (var prop in ConfigMapper.JsonOptions.GetTypeInfo(obj.GetType()).Properties)
        {
            if (prop.Get is null || prop.Set is null) continue;
            var name = prefix + prop.Name;
            var value = prop.Get(obj);
            var type = prop.PropertyType;

            if (type.IsClass && type != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(type) && value is not null)
            {
                Walk(value, name + ".", errors, clamp);
                continue;
            }

            if (Find<RangeAttribute>(prop.AttributeProvider) is { } range && value is not null)
            {
                var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                var min = Convert.ToDouble(range.Minimum, CultureInfo.InvariantCulture);
                var max = Convert.ToDouble(range.Maximum, CultureInfo.InvariantCulture);
                if (number < min || number > max)
                {
                    if (clamp)
                    {
                        var target = Math.Clamp(number, min, max);
                        var underlying = Nullable.GetUnderlyingType(type) ?? type;
                        prop.Set(obj, Convert.ChangeType(target, underlying, CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        errors.Add($"{name}: {number.ToString(CultureInfo.InvariantCulture)} is outside {min.ToString(CultureInfo.InvariantCulture)}-{max.ToString(CultureInfo.InvariantCulture)}");
                    }
                }
            }

            if (Find<AllowedValuesAttribute>(prop.AttributeProvider) is { } allowed && !allowed.Values.Contains(value))
            {
                if (clamp) prop.Set(obj, allowed.Values[0]);
                else errors.Add($"{name}: '{value}' is not one of {string.Join(", ", allowed.Values)}");
            }

            if (Find<NotEmptyAttribute>(prop.AttributeProvider) is not null && value is string s && s.Trim().Length == 0)
            {
                if (!clamp) errors.Add($"{name}: must not be empty");
            }
        }
    }

    private static T? Find<T>(ICustomAttributeProvider? attributes) where T : Attribute
        => attributes?.GetCustomAttributes(typeof(T), inherit: true).OfType<T>().FirstOrDefault();
}
