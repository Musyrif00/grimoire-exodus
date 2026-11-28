using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Grimoire.Clients.NativeRuffle
{
    /// <summary>
    /// JSON Lines envelopes exchanged with the native Ruffle engine over its
    /// two named pipes: UTF-8 without BOM, one JSON object per line, "\n".
    /// Message bodies can carry credentials, so nothing here logs them.
    /// </summary>
    internal static class NativeRuffleProtocol
    {
        /// <summary>Per-line limit in both directions, excluding the newline.</summary>
        internal const int MaximumLineBytes = 4 * 1024 * 1024;
        internal const int MaximumFunctionCharacters = 128;

        internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        private static readonly JsonSerializerSettings SerializerSettings = new JsonSerializerSettings();
        private static readonly char[] ArgumentSpecialCharacters = { ' ', '\t', '\n', '\v', '"' };

        internal static string BuildCall(long id, string function, object[] args)
        {
            if (id <= 0)
                throw new ArgumentOutOfRangeException(nameof(id));
            ValidateFunction(function);
            return EnsureWithinLimit(JsonConvert.SerializeObject(
                new
                {
                    id,
                    type = "call",
                    name = function,
                    args = args ?? Array.Empty<object>()
                },
                Formatting.None,
                SerializerSettings));
        }

        /// <summary>A call the engine runs without sending a result.</summary>
        internal static string BuildNoReplyCall(string function, object[] args)
        {
            ValidateFunction(function);
            return EnsureWithinLimit(JsonConvert.SerializeObject(
                new
                {
                    type = "call",
                    no_reply = true,
                    name = function,
                    args = args ?? Array.Empty<object>()
                },
                Formatting.None,
                SerializerSettings));
        }

        internal static string BuildExtResult(long id, string value)
        {
            JObject message = new JObject
            {
                ["id"] = id,
                ["type"] = "ext_result",
                ["value"] = value == null ? JValue.CreateNull() : new JValue(value)
            };
            return EnsureWithinLimit(message.ToString(Formatting.None));
        }

        internal static string BuildResize(int width, int height)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "{{\"type\":\"resize\",\"width\":{0},\"height\":{1}}}",
                Math.Max(1, width),
                Math.Max(1, height));
        }

        internal static string BuildShutdown()
        {
            return "{\"type\":\"shutdown\"}";
        }

        internal static byte[] EncodeLine(string message)
        {
            byte[] bytes = new byte[Utf8.GetByteCount(message) + 1];
            int written = Utf8.GetBytes(message, 0, message.Length, bytes, 0);
            bytes[written] = (byte)'\n';
            return bytes;
        }

        private static void ValidateFunction(string function)
        {
            // The engine silently drops a call without a name, which would
            // only surface as a timeout, so names are checked before sending.
            if (string.IsNullOrWhiteSpace(function) || function.Length > MaximumFunctionCharacters)
                throw new ArgumentException("A game callback name is required.", nameof(function));
        }

        private static string EnsureWithinLimit(string message)
        {
            if (message.Length > MaximumLineBytes || Utf8.GetByteCount(message) > MaximumLineBytes)
                throw new InvalidOperationException("The Ruffle game callback exceeded the safety limit.");
            return message;
        }

        /// <summary>
        /// Reads and validates the envelope of one engine message. A result
        /// stops as soon as its id is known, so a large value is parsed only
        /// once, by the waiting caller. Any other malformed or unknown
        /// message is rejected.
        /// </summary>
        internal static bool TryReadEnvelope(string line, out NativeRuffleEnvelope envelope)
        {
            envelope = null;
            if (string.IsNullOrEmpty(line))
                return false;

            NativeRuffleEnvelope candidate = new NativeRuffleEnvelope();
            try
            {
                using (JsonTextReader reader = new JsonTextReader(new StringReader(line)))
                {
                    reader.DateParseHandling = DateParseHandling.None;
                    reader.FloatParseHandling = FloatParseHandling.Double;
                    if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                        return false;
                    while (true)
                    {
                        if (!reader.Read())
                            return false;
                        if (reader.TokenType == JsonToken.EndObject)
                            break;
                        if (reader.TokenType != JsonToken.PropertyName)
                            return false;
                        string property = (string)reader.Value;
                        if (!reader.Read())
                            return false;
                        switch (property)
                        {
                            case "type":
                                if (reader.TokenType != JsonToken.String)
                                    return false;
                                candidate.Type = (string)reader.Value;
                                break;
                            case "id":
                                if (reader.TokenType != JsonToken.Integer || !(reader.Value is long))
                                    return false;
                                candidate.Id = (long)reader.Value;
                                candidate.HasId = true;
                                break;
                            case "name":
                                if (reader.TokenType != JsonToken.String)
                                    return false;
                                candidate.Name = (string)reader.Value;
                                break;
                            case "args":
                                if (reader.TokenType == JsonToken.Null)
                                    break;
                                if (reader.TokenType != JsonToken.StartArray)
                                    return false;
                                candidate.Arguments = (JArray)JToken.ReadFrom(reader);
                                break;
                            case "needs_return":
                                if (reader.TokenType != JsonToken.Boolean)
                                    return false;
                                candidate.NeedsReturn = (bool)reader.Value;
                                break;
                            case "hwnd":
                                if (!TryReadWindowHandle(reader, out ulong hwnd))
                                    return false;
                                candidate.WindowHandle = hwnd;
                                break;
                            default:
                                reader.Skip();
                                break;
                        }

                        if (candidate.HasId && string.Equals(candidate.Type, "result", StringComparison.Ordinal))
                        {
                            envelope = candidate;
                            return true;
                        }
                    }
                    if (reader.Read())
                        return false;
                }
            }
            catch (JsonException)
            {
                return false;
            }

            switch (candidate.Type)
            {
                case "ext_call":
                    if (string.IsNullOrWhiteSpace(candidate.Name)
                        || candidate.Name.Length > MaximumFunctionCharacters
                        || (candidate.NeedsReturn && !candidate.HasId))
                    {
                        return false;
                    }
                    if (candidate.Arguments == null)
                        candidate.Arguments = new JArray();
                    envelope = candidate;
                    return true;
                case "ready":
                    envelope = candidate;
                    return true;
                default:
                    // Includes a result without an id.
                    return false;
            }
        }

        private static bool TryReadWindowHandle(JsonReader reader, out ulong value)
        {
            value = 0;
            if (reader.TokenType != JsonToken.Integer)
                return false;
            if (reader.Value is long signed)
            {
                if (signed < 0)
                    return false;
                value = (ulong)signed;
                return true;
            }
            // A u64 above long.MaxValue arrives as a BigInteger.
            return ulong.TryParse(
                Convert.ToString(reader.Value, CultureInfo.InvariantCulture),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out value);
        }

        /// <summary>
        /// Quotes one argument so CommandLineToArgvW (and the MSVC/Rust
        /// runtime parsers that follow the same rules) read it back exactly.
        /// </summary>
        internal static string QuoteArgument(string argument)
        {
            if (argument == null)
                throw new ArgumentNullException(nameof(argument));
            if (argument.IndexOf('\0') >= 0)
                throw new ArgumentException("A command-line argument cannot contain a NUL character.", nameof(argument));
            if (argument.Length > 0 && argument.IndexOfAny(ArgumentSpecialCharacters) < 0)
                return argument;

            StringBuilder quoted = new StringBuilder(argument.Length + 2);
            quoted.Append('"');
            int backslashes = 0;
            foreach (char character in argument)
            {
                if (character == '\\')
                {
                    backslashes++;
                    continue;
                }
                if (character == '"')
                {
                    // Escape the preceding backslashes and the quote itself.
                    quoted.Append('\\', (backslashes * 2) + 1);
                    quoted.Append('"');
                }
                else
                {
                    quoted.Append('\\', backslashes);
                    quoted.Append(character);
                }
                backslashes = 0;
            }
            // Backslashes before the closing quote must be doubled.
            quoted.Append('\\', backslashes * 2);
            quoted.Append('"');
            return quoted.ToString();
        }

        internal static string BuildCommandLine(IEnumerable<string> arguments)
        {
            if (arguments == null)
                throw new ArgumentNullException(nameof(arguments));
            StringBuilder commandLine = new StringBuilder();
            foreach (string argument in arguments)
            {
                if (commandLine.Length > 0)
                    commandLine.Append(' ');
                commandLine.Append(QuoteArgument(argument));
            }
            return commandLine.ToString();
        }
    }

    internal sealed class NativeRuffleEnvelope
    {
        public string Type { get; set; }

        public long Id { get; set; }

        public bool HasId { get; set; }

        public string Name { get; set; }

        public JArray Arguments { get; set; }

        public bool NeedsReturn { get; set; }

        public ulong WindowHandle { get; set; }
    }

    /// <summary>
    /// An engine message that breaks the framing rules. The message text
    /// names the rule only; it never contains the offending bytes.
    /// </summary>
    internal sealed class NativeRuffleProtocolException : Exception
    {
        public NativeRuffleProtocolException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// Reads "\n"-terminated UTF-8 lines with a hard per-line byte limit,
    /// so an engine that never sends a newline cannot grow host memory.
    /// </summary>
    internal sealed class NativeRuffleLineReader
    {
        private const int ChunkBytes = 64 * 1024;

        private readonly Stream stream;
        private readonly int maximumLineBytes;
        private readonly byte[] buffer = new byte[ChunkBytes];
        private readonly MemoryStream line = new MemoryStream();
        private int offset;
        private int count;

        public NativeRuffleLineReader(Stream stream, int maximumLineBytes)
        {
            this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
            if (maximumLineBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maximumLineBytes));
            this.maximumLineBytes = maximumLineBytes;
        }

        /// <summary>
        /// Returns the next line without its terminator, or null at end of
        /// stream. A trailing partial line at end of stream is discarded.
        /// </summary>
        public string ReadLine()
        {
            line.SetLength(0);
            while (true)
            {
                if (offset == count)
                {
                    offset = 0;
                    count = stream.Read(buffer, 0, buffer.Length);
                    if (count <= 0)
                    {
                        count = 0;
                        return null;
                    }
                }

                int newline = Array.IndexOf(buffer, (byte)'\n', offset, count - offset);
                int end = newline < 0 ? count : newline;
                int length = end - offset;
                if (line.Length + length > maximumLineBytes)
                    throw new NativeRuffleProtocolException("The native Ruffle engine sent a message over the size limit.");
                line.Write(buffer, offset, length);
                offset = newline < 0 ? count : newline + 1;
                if (newline >= 0)
                    return Decode();
            }
        }

        private string Decode()
        {
            byte[] bytes = line.GetBuffer();
            int length = (int)line.Length;
            if (length > 0 && bytes[length - 1] == (byte)'\r')
                length--;
            try
            {
                return NativeRuffleProtocol.Utf8.GetString(bytes, 0, length);
            }
            catch (DecoderFallbackException)
            {
                throw new NativeRuffleProtocolException("The native Ruffle engine sent a message that is not valid UTF-8.");
            }
        }
    }
}
