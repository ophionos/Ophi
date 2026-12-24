namespace Ophi.Domain.Messages.Events;

/// <summary>
/// Sends an alert webhook again to the one target that could not take it. One message per target, so the
/// targets that did take it are not called twice. It names the target instead of its URL, which may hold a
/// token and may be corrected before the retry.
/// </summary>
public record WebhookRetryRequested(Guid TargetId, string EventType, string Json);
