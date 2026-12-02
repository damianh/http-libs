// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using DamianH.Http.StructuredFieldValues;

namespace SsrfProtection.App;

public sealed record ProxyStatusInfo(string Proxy, string? Error, string? Details, string RawHeader);

/// <summary>
/// Parses RFC 9209 <c>Proxy-Status</c> response headers using <see cref="StructuredFieldParser.ParseList"/>.
/// </summary>
public static class ProxyStatusParser
{
    public static bool TryParse(HttpResponseHeaders headers, [NotNullWhen(true)] out ProxyStatusInfo? info)
    {
        info = null;
        if (!headers.TryGetValues("Proxy-Status", out var values))
        {
            return false;
        }

        var rawHeader = string.Join(", ", values);
        if (string.IsNullOrWhiteSpace(rawHeader))
        {
            return false;
        }

        StructuredFieldList list;
        try
        {
            list = StructuredFieldParser.ParseList(rawHeader);
        }
        catch (StructuredFieldParseException)
        {
            return false;
        }

        if (list.Count == 0)
        {
            return false;
        }

        // RFC 9209 §2: members are ordered from farthest to closest proxy; inspect closest-first
        // and prefer the first member reporting an error parameter.
        ProxyStatusInfo? fallback = null;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (!list[i].TryGetItem(out var item))
            {
                continue;
            }

            var proxy = ExtractText(item.Value);
            if (proxy is null)
            {
                continue;
            }

            string? error = null;
            if (item.Parameters.TryGetValue("error", out var errorValue))
            {
                error = ExtractText(errorValue);
            }

            string? details = null;
            if (item.Parameters.TryGetValue("details", out var detailsValue))
            {
                details = ExtractText(detailsValue);
            }

            var candidate = new ProxyStatusInfo(proxy, error, details, rawHeader);
            if (error is not null)
            {
                info = candidate;
                return true;
            }

            fallback ??= candidate;
        }

        if (fallback is not null)
        {
            info = fallback;
            return true;
        }

        return false;
    }

    private static string? ExtractText(BareItem value) => value switch
    {
        TokenItem token => token.TokenValue,
        StringItem str => str.StringValue,
        _ => null,
    };
}
