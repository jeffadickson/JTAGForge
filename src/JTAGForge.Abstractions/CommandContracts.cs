namespace JTAGForge;

/// <summary>
/// Stable description of a shared typed command.
/// <satisfies id="JF-CMD-001"/>
/// </summary>
/// <param name="Id">Stable command identifier, for example <c>system.info</c>.</param>
/// <param name="Description">Human-readable description.</param>
/// <param name="RequiredCapabilities">Capabilities the host must have been granted.</param>
public sealed record class JtagCommandDescriptor(string Id, string Description, JtagCapabilities RequiredCapabilities);
