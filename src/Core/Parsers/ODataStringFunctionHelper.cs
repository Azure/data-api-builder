// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.DataApiBuilder.Core.Resolvers;
using Microsoft.OData.UriParser;

namespace Azure.DataApiBuilder.Core.Parsers
{
    /// <summary>
    /// Shared handling for the OData string functions supported in $filter and database policies:
    /// contains, startswith and endswith. The first argument must be a field and the second must
    /// resolve to a non-empty string, either a constant (including a bound claim value) or a
    /// concat of such values. Folding concat here keeps the whole search value in one parameter.
    /// </summary>
    internal static class ODataStringFunctionHelper
    {
        private const string CONTAINS = "contains";
        private const string STARTSWITH = "startswith";
        private const string ENDSWITH = "endswith";
        private const string CONCAT = "concat";

        /// <summary>
        /// Validates a string function call and returns its match type, field and resolved search value.
        /// </summary>
        /// <param name="nodeIn">The function call node.</param>
        /// <returns>The match type, the field being searched and the search value.</returns>
        /// <exception cref="NotSupportedException">The function or its arguments are not supported.</exception>
        public static (LikeMatch Match, SingleValuePropertyAccessNode Field, string Value) GetFieldAndValue(SingleValueFunctionCallNode nodeIn)
        {
            LikeMatch match = nodeIn.Name switch
            {
                CONTAINS => LikeMatch.Contains,
                STARTSWITH => LikeMatch.StartsWith,
                ENDSWITH => LikeMatch.EndsWith,
                _ => throw new NotSupportedException($"The function '{nodeIn.Name}' is not supported.")
            };

            QueryNode[] arguments = nodeIn.Parameters.ToArray();
            if (arguments.Length != 2 || Unwrap(arguments[0]) is not SingleValuePropertyAccessNode field)
            {
                throw new NotSupportedException($"The first argument of '{nodeIn.Name}' must be a field.");
            }

            string? value = FoldString(arguments[1]);
            if (string.IsNullOrEmpty(value))
            {
                throw new NotSupportedException($"The second argument of '{nodeIn.Name}' must be a non-empty string value.");
            }

            return (match, field, value);
        }

        /// <summary>
        /// String functions are only supported as conditions in their own right. Comparing their
        /// result, as in <c>startswith(title, 'A') eq true</c> or
        /// <c>(not startswith(title, 'A')) eq true</c>, is rejected rather than translated.
        /// </summary>
        /// <param name="nodeIn">The binary operator node.</param>
        /// <exception cref="NotSupportedException">A comparison operand contains a function call.</exception>
        public static void ThrowIfFunctionIsCompared(BinaryOperatorNode nodeIn)
        {
            if (nodeIn.OperatorKind is not (BinaryOperatorKind.And or BinaryOperatorKind.Or) &&
                (ContainsFunctionCall(nodeIn.Left) || ContainsFunctionCall(nodeIn.Right)))
            {
                throw new NotSupportedException("A function call cannot be used inside a comparison; use it directly as a condition.");
            }
        }

        private static bool ContainsFunctionCall(QueryNode node)
        {
            return Unwrap(node) switch
            {
                SingleValueFunctionCallNode => true,
                UnaryOperatorNode unary => ContainsFunctionCall(unary.Operand),
                BinaryOperatorNode binary => ContainsFunctionCall(binary.Left) || ContainsFunctionCall(binary.Right),
                _ => false
            };
        }

        /// <summary>
        /// Resolves a node to a string when it is a string constant or a concat of string constants.
        /// Returns null for anything else, including null values.
        /// </summary>
        private static string? FoldString(QueryNode node)
        {
            switch (Unwrap(node))
            {
                case ConstantNode { Value: string value }:
                    return value;
                case SingleValueFunctionCallNode { Name: CONCAT } concat:
                    QueryNode[] parts = concat.Parameters.ToArray();
                    if (parts.Length != 2)
                    {
                        return null;
                    }

                    string? left = FoldString(parts[0]);
                    string? right = FoldString(parts[1]);
                    return left is null || right is null ? null : left + right;
                default:
                    return null;
            }
        }

        private static QueryNode Unwrap(QueryNode node)
        {
            while (node is ConvertNode convertNode)
            {
                node = convertNode.Source;
            }

            return node;
        }
    }
}
