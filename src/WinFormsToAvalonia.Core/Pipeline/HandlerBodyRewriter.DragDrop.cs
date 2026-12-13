using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WinFormsToAvalonia.Core.Emission;
using WinFormsToAvalonia.Core.Mapping;
using WinFormsToAvalonia.Core.Model;
using WinFormsToAvalonia.Core.Parsing;
using WinFormsToAvalonia.Core.Semantics;

namespace WinFormsToAvalonia.Core.Pipeline;

/// <summary>
/// Drag-and-drop payload queries and reads.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    /// <summary>
    /// <c>e.Data.GetDataPresent(DataFormats.FileDrop)</c> -> <c>e.DataTransfer.Contains(DataFormat.File)</c>,
    /// the one thing a translated body may ask a drag payload.
    /// </summary>
    /// <remarks>
    /// Matched as a whole shape rather than assembled from parts, because not one part of it
    /// survives on its own: Avalonia 12 renamed the property (<c>Data</c> -> <c>DataTransfer</c>),
    /// changed its type (<c>IDataObject</c> -> <c>IDataTransfer</c>, with different method names),
    /// and replaced the format constants (<c>DataFormats.FileDrop</c> -> <c>DataFormat.File</c>).
    /// Reading the payload itself (<c>GetData</c>) is left alone - Avalonia hands back storage
    /// items rather than a <c>string[]</c>, which is a change of shape, not of spelling.
    /// </remarks>
    private static bool TryRewriteDragDataQuery(
        InvocationExpressionSyntax invocation, IRewriteTarget target, out string text)
    {
        text = "";

        if (invocation.Expression is not MemberAccessExpressionSyntax
            {
                Name.Identifier.ValueText: "GetDataPresent",
                Expression: var dataReceiver,
            }
            || StripSuppression(dataReceiver) is not MemberAccessExpressionSyntax
            {
                Name.Identifier.ValueText: "Data",
                Expression: var argsReceiver,
            }
            || !target.TryResolveEventArgsParameter(argsReceiver, "DragEventArgs", out var parameterName)
            || invocation.ArgumentList.Arguments is not [{ Expression: var formatArgument }]
            || formatArgument is not MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.ValueText: "DataFormats" },
                Name.Identifier.ValueText: var formatName,
            }
            || !DataFormatNames.TryGetValue(formatName, out var avaloniaFormat))
        {
            return false;
        }

        text = $"{parameterName}.DataTransfer.Contains(DataFormat.{avaloniaFormat})";
        return true;
    }

    /// <summary>
    /// <c>(string[])e.Data.GetData(DataFormats.FileDrop)</c> - reading a dropped file list.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A change of shape rather than of spelling, and it took a while to decide it was worth
    /// making: WinForms hands back an array of paths, Avalonia an array of storage items. The
    /// *content* is the same set of files, and <c>IStorageItem.Path</c> is a <c>Uri</c> whose
    /// <c>LocalPath</c> is exactly the string WinForms would have given - so the conversion is
    /// exact, it just is not a rename.
    /// </para>
    /// <para>
    /// The null-forgiving operator is kept rather than dropped, unlike everywhere else in this
    /// rewriter. Both sides return null when the drop carried no files, and the original code -
    /// either through its own <c>!</c> or by being written where the cast produced a non-nullable
    /// array - treats the result as non-null. Emitting <c>string[]?</c> instead would make the
    /// very next line (<c>files.Length</c>) a nullable warning in a project that must build
    /// warning-free.
    /// </para>
    /// <para>
    /// Only <c>FileDrop</c>, and only into a <c>string[]</c>. Every other format is a different
    /// payload with a different shape.
    /// </para>
    /// </remarks>
    private static bool TryRewriteDragPayloadRead(
        CastExpressionSyntax cast, IRewriteTarget target, out string text)
    {
        text = "";

        if (cast.Type is not ArrayTypeSyntax { ElementType: PredefinedTypeSyntax { Keyword.ValueText: "string" } }
            || StripSuppression(cast.Expression) is not InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax
                {
                    Name.Identifier.ValueText: "GetData",
                    Expression: var dataReceiver,
                },
                ArgumentList.Arguments:
                [{
                    Expression: MemberAccessExpressionSyntax
                    {
                        Expression: IdentifierNameSyntax { Identifier.ValueText: "DataFormats" },
                        Name.Identifier.ValueText: "FileDrop",
                    },
                }],
            }
            || StripSuppression(dataReceiver) is not MemberAccessExpressionSyntax
            {
                Name.Identifier.ValueText: "Data",
                Expression: var argsReceiver,
            }
            || !target.TryResolveEventArgsParameter(argsReceiver, "DragEventArgs", out var parameterName))
        {
            return false;
        }

        text = $"{parameterName}.DataTransfer.TryGetFiles()!.Select(w2aFile => w2aFile.Path.LocalPath).ToArray()";
        target.Requirements.RequiredUsings.Add("System.Linq");
        return true;
    }
}
