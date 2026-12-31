// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Caching.Hybrid;

namespace DamianH.Http.HybridCacheHandler;

internal sealed class CachedHttpEntrySerializer : IHybridCacheSerializer<CachedHttpEntry?>
{
    public CachedHttpEntry? Deserialize(ReadOnlySequence<byte> source)
    {
        var reader = new Utf8JsonReader(source);
        return JsonSerializer.Deserialize(ref reader, CachedHttpEntryJsonContext.Default.CachedHttpEntry);
    }

    public void Serialize(CachedHttpEntry? value, IBufferWriter<byte> target)
    {
        using var writer = new Utf8JsonWriter(target);
        JsonSerializer.Serialize(writer, value, (JsonTypeInfo)CachedHttpEntryJsonContext.Default.CachedHttpEntry);
    }
}

[JsonSerializable(typeof(CachedHttpEntry))]
internal sealed partial class CachedHttpEntryJsonContext : JsonSerializerContext;
