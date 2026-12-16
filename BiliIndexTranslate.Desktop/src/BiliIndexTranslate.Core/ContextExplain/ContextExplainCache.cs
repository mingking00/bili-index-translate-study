using BiliIndexTranslate.Core.Translation;

namespace BiliIndexTranslate.Core.ContextExplain;

/// <summary>
/// Cache key for R1 context explanation, strictly isolated from <see cref="TranslationCache"/>.
/// Incorporates exact sentence, UTF-16 [Start, End), language pair, service config identity,
/// effective model, prompt version, and matched glossary signature.
/// </summary>
public readonly record struct ContextExplainCacheKey(
    string Sentence,
    int Start,
    int End,
    string SourceLanguage,
    string TargetLanguageCode,
    string ServiceConfigId,
    string EffectiveModel,
    string PromptVersion,
    string GlossarySignature)
{
    public static ContextExplainCacheKey For(ContextExplainRequest request, string effectiveModel, string normalizedEndpoint)
    {
        var configId = string.IsNullOrWhiteSpace(request.ServiceConfigId)
            ? normalizedEndpoint
            : $"{request.ServiceConfigId.Trim()}|{normalizedEndpoint}";
        var glossarySig = request.IncludeGlossary
            ? GlossaryEngine.Signature(GlossaryEngine.MatchHits(request.GlossaryText, request.Span.Sentence))
            : string.Empty;
        return new ContextExplainCacheKey(
            request.Span.Sentence,
            request.Span.Start,
            request.Span.End,
            (request.SourceLanguage ?? "auto").Trim(),
            (request.TargetLanguageCode ?? string.Empty).Trim(),
            configId,
            effectiveModel,
            ContextExplainProtocol.PromptVersion,
            glossarySig);
    }
}

public sealed record ContextExplainCacheEntry(
    ContextExplainAnswer Answer,
    ContextEvidenceValidation EvidenceValidation,
    RequestRoute Route,
    string EffectiveModel,
    DateTimeOffset StoredAt);

/// <summary>Volatile in-memory LRU cache dedicated exclusively to R1 context explanations.</summary>
public sealed class ContextExplainCache
{
    private readonly object _gate = new();
    private readonly Dictionary<ContextExplainCacheKey, LinkedListNode<(ContextExplainCacheKey Key, ContextExplainCacheEntry Entry)>> _map = new();
    private readonly LinkedList<(ContextExplainCacheKey Key, ContextExplainCacheEntry Entry)> _lru = new();
    private readonly int _capacity;
    private readonly TimeSpan _ttl;
    private readonly Func<DateTimeOffset> _clock;

    public ContextExplainCache(int capacity = 64, TimeSpan? ttl = null, Func<DateTimeOffset>? clock = null)
    {
        _capacity = Math.Max(1, capacity);
        _ttl = ttl ?? TimeSpan.FromHours(1);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public int Count { get { lock (_gate) return _map.Count; } }
    public long Hits { get; private set; }
    public long Misses { get; private set; }

    public bool TryGet(ContextExplainCacheKey key, out ContextExplainCacheEntry entry)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                if (_clock() - node.Value.Entry.StoredAt <= _ttl)
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                    entry = node.Value.Entry;
                    Hits++;
                    return true;
                }

                _lru.Remove(node);
                _map.Remove(key);
            }

            Misses++;
            entry = null!;
            return false;
        }
    }

    public void Set(ContextExplainCacheKey key, ContextExplainCacheEntry entry)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _lru.Remove(existing);
                _map.Remove(key);
            }

            var node = new LinkedListNode<(ContextExplainCacheKey, ContextExplainCacheEntry)>((key, entry));
            _lru.AddFirst(node);
            _map[key] = node;
            while (_map.Count > _capacity && _lru.Last is { } oldest)
            {
                _lru.RemoveLast();
                _map.Remove(oldest.Value.Key);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
        }
    }
}
