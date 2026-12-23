using Hookline.Core.Security;
using Hookline.Core.Validation;
using Hookline.Infrastructure.Demo;

namespace Hookline.Api.Routes;

/// <summary>Collects every problem with a request, so callers can fix them all in one go.</summary>
internal sealed class RequestValidator
{
    private readonly Dictionary<string, string[]> _problems = [];

    public bool Failed => _problems.Count > 0;

    public IReadOnlyDictionary<string, string[]> Problems => _problems;

    public RequestValidator Require(bool valid, string field, string message)
    {
        if (!valid)
        {
            _problems[field] = [message];
        }

        return this;
    }

    public RequestValidator Url(string? url, bool allowInsecure, DemoOptions demo)
    {
        var problem = EndpointUrl.Validate(url, allowInsecure)
            ?? (demo.Allows(url) ? null : $"This demo only sends webhooks to itself. Try {demo.ReceiverUrl}my-endpoint.");
        return Require(problem is null, "url", problem ?? "");
    }

    public RequestValidator Description(string? description) => Require(
        description is not { Length: > InputRules.MaxDescriptionLength },
        "description",
        $"Use at most {InputRules.MaxDescriptionLength} characters.");

    public RequestValidator EventTypes(IReadOnlyList<string>? eventTypes) => Require(
        eventTypes is null || (eventTypes.Count <= InputRules.MaxEventTypesPerEndpoint && eventTypes.All(InputRules.IsEventType)),
        "eventTypes",
        $"Use at most {InputRules.MaxEventTypesPerEndpoint} names like 'order.created'.");
}
