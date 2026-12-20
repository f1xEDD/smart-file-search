namespace SmartFileSearch.Core.Answers;

/// <summary>Availability of the configured local answer model.</summary>
public enum ModelStatus
{
    /// <summary>The model file passed discovery checks.</summary>
    Ready,
    /// <summary>The configured file could not be found.</summary>
    Missing,
    /// <summary>The file could not be read as a supported local model.</summary>
    Invalid,
    /// <summary>Native initialization failed for this file.</summary>
    LoadFailed
}

/// <summary>Compute backend for one local model.</summary>
public enum AnswerBackend
{
    /// <summary>CPU execution.</summary>
    Cpu,
    /// <summary>Offload to a Vulkan device.</summary>
    Vulkan,
    /// <summary>Offload to an Apple Metal device.</summary>
    Metal
}

/// <summary>Model availability, automatic thread limit, and active backend when loaded.</summary>
public sealed record AnswerModelInfo(ModelStatus Status, int DefaultThreads, AnswerBackend? Backend = null);
