using Nomad.Core.Protocol;

namespace Nomad.Core.Runtime;

/// <summary>
/// A prompt queued behind a running turn inside a headless <see cref="SessionRuntime"/>.
/// </summary>
public sealed record SessionQueueItem(
    string Id,
    string Text,
    IReadOnlyList<PromptImage>? Images = null,
    string? From = null);
