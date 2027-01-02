// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Azure.DataApiBuilder.Core.Resolvers
{
    /// <summary>
    /// Where a search value must appear in a string.
    /// </summary>
    internal enum LikeMatch
    {
        Contains,
        StartsWith,
        EndsWith
    }

    /// <summary>
    /// Builds LIKE patterns with escaped wildcards.
    /// </summary>
    internal static class SqlLikePattern
    {
        public static string Create(LikeMatch match, string value, char escapeCharacter = '\\')
        {
            string escaped = Escape(value, escapeCharacter);
            return match switch
            {
                LikeMatch.Contains => $"%{escaped}%",
                LikeMatch.StartsWith => $"{escaped}%",
                LikeMatch.EndsWith => $"%{escaped}",
                _ => throw new ArgumentOutOfRangeException(nameof(match))
            };
        }

        public static string Escape(string input, char escapeCharacter)
        {
            input = input.Replace($"{escapeCharacter}", $"{escapeCharacter}{escapeCharacter}");
            input = input.Replace("%", $"{escapeCharacter}%");
            input = input.Replace("[", $"{escapeCharacter}[");
            input = input.Replace("]", $"{escapeCharacter}]");
            input = input.Replace("_", $"{escapeCharacter}_");
            return input;
        }
    }
}
