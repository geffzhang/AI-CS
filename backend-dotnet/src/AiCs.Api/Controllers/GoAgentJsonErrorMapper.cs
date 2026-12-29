using System.Text;
using System.Text.Json;

namespace AiCs.Api.Controllers;

internal static class GoAgentJsonErrorMapper
{
    private const string GoRequestTypeName = "createAgentRequest";
    private const string GoTopLevelRequestTypeName = "controller.createAgentRequest";

    public static string Map(string json, JsonException exception)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "EOF";
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return MapTypeError(document.RootElement);
        }
        catch (JsonException)
        {
            return MapSyntaxError(json, exception);
        }
    }

    private static string MapTypeError(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Null)
        {
            return "EOF";
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return $"json: cannot unmarshal {GoJsonType(root.ValueKind)} into Go value of type {GoTopLevelRequestTypeName}";
        }

        foreach (var property in root.EnumerateObject())
        {
            var field = property.Name.ToLowerInvariant();
            if (!IsSupportedAgentField(field))
            {
                continue;
            }

            var element = property.Value;
            if (field is "username" or "password" or "role")
            {
                if (element.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    return StructFieldError(element.ValueKind, field, "string");
                }
            }
            else if (field == "permissions" && element.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
            {
                return StructFieldError(element.ValueKind, field, "[]string");
            }
            else if (field == "permissions" && element.ValueKind == JsonValueKind.Array)
            {
                foreach (var permission in element.EnumerateArray())
                {
                    if (permission.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    {
                        return StructFieldError(permission.ValueKind, field, "string");
                    }
                }
            }
        }

        return $"json: cannot unmarshal object into Go value of type {GoRequestTypeName}";
    }

    private static string MapSyntaxError(string json, JsonException exception)
    {
        var trimmed = json.Trim();
        if (trimmed.Length == 0)
        {
            return "EOF";
        }

        if (IsErrorAtEndOfInput(json, exception)
            && (HasUnclosedJsonStructure(trimmed) || IsIncompleteLiteral(trimmed)))
        {
            return "unexpected EOF";
        }

        if (TryMapMissingValue(trimmed, out var missingValueError))
        {
            return missingValueError;
        }

        if (TryMapLiteralError(trimmed, out var literalError))
        {
            return literalError;
        }

        var character = CharacterAtError(json, exception);
        var expectedToken = IsExpectingObjectKey(json, exception) ? "object key string" : "value";
        return $"invalid character '{FormatCharacter(character)}' looking for beginning of {expectedToken}";
    }

    private static bool TryMapLiteralError(string json, out string error)
    {
        error = string.Empty;
        var first = json[0];
        var literal = first switch
        {
            'n' => "null",
            't' => "true",
            'f' => "false",
            _ => null
        };
        if (literal is null)
        {
            return false;
        }

        for (var index = 1; index < literal.Length; index++)
        {
            if (index >= json.Length)
            {
                error = "unexpected EOF";
                return true;
            }

            if (json[index] != literal[index])
            {
                error = $"invalid character '{FormatCharacter(json[index])}' in literal {literal} (expecting '{literal[index]}')";
                return true;
            }
        }

        return false;
    }

    private static bool TryMapMissingValue(string json, out string error)
    {
        error = string.Empty;
        for (var index = 0; index < json.Length; index++)
        {
            if (json[index] != ':')
            {
                continue;
            }

            var valueIndex = index + 1;
            while (valueIndex < json.Length && char.IsWhiteSpace(json[valueIndex]))
            {
                valueIndex++;
            }

            if (valueIndex < json.Length && json[valueIndex] is '}' or ']')
            {
                error = $"invalid character '{FormatCharacter(json[valueIndex])}' looking for beginning of value";
                return true;
            }
        }

        return false;
    }

    private static bool HasUnclosedJsonStructure(string json)
    {
        var openStructures = new Stack<char>();
        var insideString = false;
        var escaped = false;
        foreach (var character in json)
        {
            if (insideString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '"')
                {
                    insideString = false;
                }

                continue;
            }

            if (character == '"')
            {
                insideString = true;
            }
            else if (character is '{' or '[')
            {
                openStructures.Push(character);
            }
            else if (character is '}' or ']')
            {
                if (openStructures.Count == 0)
                {
                    return false;
                }

                openStructures.Pop();
            }
        }

        return insideString || openStructures.Count > 0;
    }

    private static bool IsIncompleteLiteral(string json) =>
        "null".StartsWith(json, StringComparison.Ordinal)
        || "true".StartsWith(json, StringComparison.Ordinal)
        || "false".StartsWith(json, StringComparison.Ordinal);

    private static char CharacterAtError(string json, JsonException exception)
    {
        return json[CharacterIndexAtError(json, exception)];
    }

    private static bool IsExpectingObjectKey(string json, JsonException exception)
    {
        var errorIndex = CharacterIndexAtError(json, exception);
        var containers = new Stack<(char Kind, char LastToken)>();
        var insideString = false;
        var escaped = false;

        for (var index = 0; index < errorIndex; index++)
        {
            var character = json[index];
            if (insideString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '"')
                {
                    insideString = false;
                }

                continue;
            }

            if (character == '"')
            {
                SetLastToken(containers, character);
                insideString = true;
            }
            else if (char.IsWhiteSpace(character))
            {
                continue;
            }
            else if (character is '{' or '[')
            {
                SetLastToken(containers, character);
                containers.Push((character, character));
            }
            else if (character is '}' or ']')
            {
                if (containers.Count > 0)
                {
                    containers.Pop();
                    SetLastToken(containers, character);
                }
            }
            else
            {
                SetLastToken(containers, character);
            }
        }

        return containers.TryPeek(out var current)
            && current.Kind == '{'
            && current.LastToken is '{' or ',';
    }

    private static void SetLastToken(Stack<(char Kind, char LastToken)> containers, char token)
    {
        if (containers.Count == 0)
        {
            return;
        }

        var current = containers.Pop();
        containers.Push((current.Kind, token));
    }

    private static int CharacterIndexAtError(string json, JsonException exception)
    {
        var line = (int)(exception.LineNumber ?? 0);
        var lineStart = 0;
        for (var currentLine = 0; currentLine < line; currentLine++)
        {
            var newline = json.IndexOf('\n', lineStart);
            if (newline < 0)
            {
                return json.Length - 1;
            }

            lineStart = newline + 1;
        }

        var lineEnd = json.IndexOf('\n', lineStart);
        if (lineEnd < 0)
        {
            lineEnd = json.Length;
        }

        var bytePosition = (int)(exception.BytePositionInLine ?? 0);
        var characterIndex = lineStart;
        var bytesRead = 0;
        while (characterIndex < lineEnd && bytesRead < bytePosition)
        {
            var rune = Rune.GetRuneAt(json, characterIndex);
            if (bytesRead + rune.Utf8SequenceLength > bytePosition)
            {
                break;
            }

            bytesRead += rune.Utf8SequenceLength;
            characterIndex += rune.Utf16SequenceLength;
        }

        return characterIndex < json.Length ? characterIndex : json.Length - 1;
    }

    private static bool IsErrorAtEndOfInput(string json, JsonException exception)
    {
        var line = (int)(exception.LineNumber ?? 0);
        var lineStart = 0;
        for (var currentLine = 0; currentLine < line; currentLine++)
        {
            var newline = json.IndexOf('\n', lineStart);
            if (newline < 0)
            {
                return true;
            }

            lineStart = newline + 1;
        }

        var lineEnd = json.IndexOf('\n', lineStart);
        if (lineEnd < 0)
        {
            lineEnd = json.Length;
        }

        var lineLengthInBytes = Encoding.UTF8.GetByteCount(json.AsSpan(lineStart, lineEnd - lineStart));
        return (exception.BytePositionInLine ?? 0) >= lineLengthInBytes;
    }

    private static bool IsSupportedAgentField(string field) =>
        field is "username" or "password" or "role" or "permissions";

    private static string StructFieldError(JsonValueKind kind, string field, string goType) =>
        $"json: cannot unmarshal {GoJsonType(kind)} into Go struct field {GoRequestTypeName}.{field} of type {goType}";

    private static string GoJsonType(JsonValueKind kind) =>
        kind switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "bool",
            JsonValueKind.Object => "object",
            JsonValueKind.Array => "array",
            JsonValueKind.Null => "null",
            _ => "value"
        };

    private static string FormatCharacter(char character) =>
        character switch
        {
            '\n' => "\\n",
            '\r' => "\\r",
            '\t' => "\\t",
            '\'' => "\\'",
            '\\' => "\\\\",
            _ => character.ToString()
        };
}
