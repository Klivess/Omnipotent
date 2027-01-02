using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services
{
    /// <summary>
    /// The one JSON body reader for the Demiurge and KliveAgent routes.
    ///
    /// Before this, every POST route parsed its body on its own - <c>JObject.Parse(text)</c> then a raw
    /// <c>(string?)</c>/<c>(int?)</c>/<c>(bool?)</c> cast, or <c>JsonConvert.DeserializeObject&lt;dynamic&gt;</c> -
    /// so a field of the wrong JSON type threw a .NET conversion error into the route's 500 catch-all
    /// and echoed it, and a JSON boolean handed to a string field was silently coerced to "True".
    ///
    /// <para><b>DateParseHandling.None.</b> <c>JObject.Parse</c> turns a string such as
    /// "2026-12-30T10:00:00Z" into a Date token, so any reader that accepts only String tokens refuses a
    /// message that is just a timestamp (and the old pipeline quietly rewrote the text to
    /// "12/30/2026 10:00:00"). <see cref="TryParse"/> therefore reads through a
    /// <see cref="JsonTextReader"/> with DateParseHandling.None - the same reason
    /// StimulusHookStore.Validate reads its timer source spec that way - so a timestamp stays the String
    /// token it was typed as. A Date token produced elsewhere is still rendered back to its round-trip
    /// ISO text by the readers below rather than refused.</para>
    ///
    /// Each reader keeps the old default for an absent or JSON-null field, reads a correctly typed field
    /// exactly as the old cast did, and returns false with a message naming the field otherwise, so the
    /// route answers its own 400 instead of a 500.
    /// </summary>
    internal static class JsonBody
    {
        /// <summary>The request's JSON body as an object, or null when there is none.
        /// Whitespace/empty is no body and is not an error; anything that is not a JSON object (an
        /// array, a scalar, invalid JSON) is an error naming the body.</summary>
        internal static JObject? TryParse(string? raw, out string? error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            try
            {
                using var reader = new JsonTextReader(new StringReader(raw))
                {
                    // Keeps a bare timestamp a String token instead of a Date token (see the class note).
                    DateParseHandling = DateParseHandling.None,
                };
                JToken token = JToken.ReadFrom(reader);
                // ReadFrom stops at the end of the first value, so "{"a":1} x" would otherwise pass.
                // JObject.Parse threw on trailing content; a single Read() keeps that strictness.
                if (token.Type == JTokenType.Object && !reader.Read()) return (JObject)token;
            }
            catch (JsonException) { }
            error = "The request body must be a JSON object.";
            return null;
        }

        /// <summary>Reads one string field, "" when the field is absent or null.</summary>
        internal static bool Text(JObject? body, string field, bool trim, out string value, out string? error)
        {
            bool ok = Text(body, field, "", trim, out value, out error);
            return ok;
        }

        /// <summary>Reads one string field into <paramref name="value"/>. Absent or null takes
        /// <paramref name="fallback"/>. A String token is taken verbatim; a Date token (a bare ISO
        /// timestamp parsed by a caller that did not use <see cref="TryParse"/>) is rendered back to its
        /// round-trip ISO text, never refused; a token of any other JSON type is rejected naming the
        /// field - a JSON boolean must not become the string "True", and a number/object/array must not
        /// throw into the 500 catch-all.</summary>
        internal static bool Text(JObject? body, string field, string fallback, bool trim, out string value, out string? error)
        {
            value = fallback;
            if (!TryReadText(body, field, out string? raw, out error)) return false;
            if (raw == null) return true;   // absent or JSON null: keep the fallback
            value = trim ? raw.Trim() : raw;
            return true;
        }

        /// <summary>Like <see cref="Text(JObject, string, string, bool, out string, out string?)"/> but
        /// null when the field is absent or JSON-null, preserving <c>(string?)body["x"]</c>.</summary>
        internal static bool TextOrNull(JObject? body, string field, bool trim, out string? value, out string? error)
        {
            value = null;
            if (!TryReadText(body, field, out string? raw, out error)) return false;
            if (raw == null) return true;
            value = trim ? raw.Trim() : raw;
            return true;
        }

        /// <summary>Reads one boolean field. Absent or null keeps <paramref name="fallback"/>; a Boolean
        /// token, or the string "true"/"false" (which <c>(bool?)</c> also accepted), is read; anything
        /// else - including the JSON number 1/0 and the strings "1"/"0", which threw a FormatException
        /// inside <c>(bool?)</c> on master - is rejected naming the field.</summary>
        internal static bool Flag(JObject? body, string field, bool fallback, out bool value, out string? error)
        {
            value = fallback;
            error = null;
            if (body == null) return true;
            JToken? token = body[field];
            if (token == null || token.Type == JTokenType.Null) return true;
            if (token.Type == JTokenType.Boolean)
            {
                value = token.Value<bool>();
                return true;
            }
            if (token.Type == JTokenType.String && bool.TryParse(token.ToString(), out bool parsed))
            {
                value = parsed;
                return true;
            }
            error = "'" + field + "' must be true or false.";
            return false;
        }

        /// <summary>Reads one whole-number field into <paramref name="value"/>, TRUNCATING a float
        /// toward zero - exactly what the merged #50 <c>BodyInt</c> did (2.7 to 2, 3.5 to 3, -2.7 to -2,
        /// 3.9 to 3), so an accepted request keeps master's value. A float is never rounded to the
        /// nearest whole number. Absent or null keeps <paramref name="fallback"/>; a wrong JSON type, a
        /// non-numeric string or anything outside Int32 is rejected naming the field.</summary>
        internal static bool Int32(JObject? body, string field, int fallback, out int value, out string? error)
        {
            value = fallback;
            error = null;
            if (body == null) return true;
            JToken? token = body[field];
            if (token == null || token.Type == JTokenType.Null) return true;
            double number;
            if (!TryReadNumber(token, out number))
            {
                error = "'" + field + "' must be a whole number.";
                return false;
            }
            if (double.IsNaN(number) || double.IsInfinity(number) || number < int.MinValue || number > int.MaxValue)
            {
                error = "'" + field + "' must be a whole number.";
                return false;
            }
            value = (int)number;
            return true;
        }

        /// <summary>Reads one numeric field (native number or numeric string) into <paramref name="value"/>.
        /// Absent or null keeps <paramref name="fallback"/>; any other token type, a non-numeric string,
        /// or a non-finite number is rejected with a message naming the field.</summary>
        internal static bool Number(JObject? body, string field, double fallback, out double value, out string? error)
        {
            value = fallback;
            error = null;
            if (body == null) return true;
            JToken? token = body[field];
            if (token == null || token.Type == JTokenType.Null) return true;
            double number;
            if (!TryReadNumber(token, out number))
            {
                error = "'" + field + "' must be a number.";
                return false;
            }
            if (double.IsNaN(number) || double.IsInfinity(number))
            {
                error = "'" + field + "' must be a finite number.";
                return false;
            }
            value = number;
            return true;
        }

        /// <summary>A JSON number, or a string that parses as one in the invariant culture.</summary>
        private static bool TryReadNumber(JToken token, out double number)
        {
            number = 0;
            try
            {
                if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
                {
                    number = token.Value<double>();
                    return true;
                }
                if (token.Type == JTokenType.String &&
                    double.TryParse(token.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                {
                    return true;
                }
            }
            catch
            {
                return false;
            }
            return false;
        }

        /// <summary>The string a text field carries, or null when the field is absent or JSON-null.
        /// Sets <paramref name="error"/> and returns false for a token that is not text.</summary>
        private static bool TryReadText(JObject? body, string field, out string? raw, out string? error)
        {
            raw = null;
            error = null;
            if (body == null) return true;
            JToken? token = body[field];
            if (token == null || token.Type == JTokenType.Null) return true;
            if (token.Type == JTokenType.String)
            {
                raw = token.Value<string>() ?? "";
                return true;
            }
            if (token.Type == JTokenType.Date)
            {
                // A Date token only reaches us from a JObject parsed without TryParse; render it back to
                // the round-trip ISO text the caller sent instead of refusing a timestamp as "not a string".
                raw = token.ToString(Formatting.None).Trim('"');
                return true;
            }
            error = "'" + field + "' must be a string.";
            return false;
        }
    }
}
