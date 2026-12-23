using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Weft.Scripting.Debugging.Dap;

// The messages of the Debug Adapter Protocol (https://microsoft.github.io/debug-adapter-protocol/), only the fields this adapter reads or writes. This is the protocol's wire format, not an engine format.

/// <summary>A request, response or event: the three share this envelope.</summary>
internal sealed class DapMessage
{
    [JsonPropertyName("seq")]
    public int Seq { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("command")]
    public string? Command { get; set; }

    [JsonPropertyName("request_seq")]
    public int? RequestSeq { get; set; }

    [JsonPropertyName("success")]
    public bool? Success { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("event")]
    public string? Event { get; set; }

    [JsonPropertyName("arguments")]
    public JsonElement? Arguments { get; set; }

    [JsonPropertyName("body")]
    public JsonElement? Body { get; set; }
}

internal sealed class InitializeArguments
{
    public string? ClientId { get; set; }

    public string? ClientName { get; set; }

    public string? AdapterId { get; set; }

    public bool? LinesStartAt1 { get; set; }

    public bool? ColumnsStartAt1 { get; set; }

    public string? PathFormat { get; set; }
}

internal sealed class ExceptionBreakpointsFilter
{
    public string Filter { get; set; } = "";

    public string Label { get; set; } = "";

    public string? Description { get; set; }

    public bool Default { get; set; }
}

internal sealed class Capabilities
{
    public bool SupportsConfigurationDoneRequest { get; set; }

    public bool SupportsConditionalBreakpoints { get; set; }

    public bool SupportsHitConditionalBreakpoints { get; set; }

    public bool SupportsLogPoints { get; set; }

    public bool SupportsSetVariable { get; set; }

    public bool SupportsEvaluateForHovers { get; set; }

    public bool SupportsExceptionInfoRequest { get; set; }

    public bool SupportTerminateDebuggee { get; set; }

    public List<ExceptionBreakpointsFilter>? ExceptionBreakpointFilters { get; set; }
}

internal sealed class DapSource
{
    public string? Name { get; set; }

    public string? Path { get; set; }

    public int? SourceReference { get; set; }

    public string? PresentationHint { get; set; }
}

internal sealed class DapSourceBreakpoint
{
    public int Line { get; set; }

    public int? Column { get; set; }

    public string? Condition { get; set; }

    public string? HitCondition { get; set; }

    public string? LogMessage { get; set; }
}

internal sealed class SetBreakpointsArguments
{
    public DapSource? Source { get; set; }

    public List<DapSourceBreakpoint>? Breakpoints { get; set; }

    public List<int>? Lines { get; set; }
}

internal sealed class DapBreakpoint
{
    public int? Id { get; set; }

    public bool Verified { get; set; }

    public string? Message { get; set; }

    public DapSource? Source { get; set; }

    public int? Line { get; set; }
}

internal sealed class SetBreakpointsBody
{
    public List<DapBreakpoint> Breakpoints { get; set; } = [];
}

internal sealed class SetExceptionBreakpointsArguments
{
    public List<string>? Filters { get; set; }
}

internal sealed class ThreadsBody
{
    public List<DapThread> Threads { get; set; } = [];
}

internal sealed class DapThread
{
    public int Id { get; set; }

    public string Name { get; set; } = "";
}

internal sealed class ThreadArguments
{
    public int ThreadId { get; set; }
}

internal sealed class StackTraceArguments
{
    public int ThreadId { get; set; }

    public int? StartFrame { get; set; }

    public int? Levels { get; set; }
}

internal sealed class DapStackFrame
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public DapSource? Source { get; set; }

    public int Line { get; set; }

    public int Column { get; set; }

    public string? PresentationHint { get; set; }
}

internal sealed class StackTraceBody
{
    public List<DapStackFrame> StackFrames { get; set; } = [];

    public int TotalFrames { get; set; }
}

internal sealed class ScopesArguments
{
    public int FrameId { get; set; }
}

internal sealed class DapScope
{
    public string Name { get; set; } = "";

    public int VariablesReference { get; set; }

    public bool Expensive { get; set; }

    public int? NamedVariables { get; set; }
}

internal sealed class ScopesBody
{
    public List<DapScope> Scopes { get; set; } = [];
}

internal sealed class VariablesArguments
{
    public int VariablesReference { get; set; }

    public string? Filter { get; set; }

    public int? Start { get; set; }

    public int? Count { get; set; }
}

internal sealed class DapVariable
{
    public string Name { get; set; } = "";

    public string Value { get; set; } = "";

    public string? Type { get; set; }

    public int VariablesReference { get; set; }

    public int? NamedVariables { get; set; }

    public int? IndexedVariables { get; set; }
}

internal sealed class VariablesBody
{
    public List<DapVariable> Variables { get; set; } = [];
}

internal sealed class EvaluateArguments
{
    public string Expression { get; set; } = "";

    public int? FrameId { get; set; }

    public string? Context { get; set; }
}

internal sealed class EvaluateBody
{
    public string Result { get; set; } = "";

    public string? Type { get; set; }

    public int VariablesReference { get; set; }
}

internal sealed class SetVariableArguments
{
    public int VariablesReference { get; set; }

    public string Name { get; set; } = "";

    public string Value { get; set; } = "";
}

internal sealed class SetVariableBody
{
    public string Value { get; set; } = "";

    public string? Type { get; set; }

    public int VariablesReference { get; set; }
}

internal sealed class ContinueBody
{
    public bool AllThreadsContinued { get; set; } = true;
}

internal sealed class DisconnectArguments
{
    public bool? Restart { get; set; }

    public bool? TerminateDebuggee { get; set; }
}

internal sealed class SourceArguments
{
    public DapSource? Source { get; set; }

    public int SourceReference { get; set; }
}

internal sealed class SourceBody
{
    public string Content { get; set; } = "";

    public string? MimeType { get; set; }
}

internal sealed class ExceptionDetails
{
    public string? Message { get; set; }

    public string? TypeName { get; set; }
}

internal sealed class ExceptionInfoBody
{
    public string ExceptionId { get; set; } = "";

    public string? Description { get; set; }

    public string BreakMode { get; set; } = "always";

    public ExceptionDetails? Details { get; set; }
}

internal sealed class StoppedEventBody
{
    public string Reason { get; set; } = "";

    public string? Description { get; set; }

    public int? ThreadId { get; set; }

    public bool AllThreadsStopped { get; set; } = true;

    public string? Text { get; set; }

    public List<int>? HitBreakpointIds { get; set; }
}

internal sealed class ContinuedEventBody
{
    public int ThreadId { get; set; }

    public bool AllThreadsContinued { get; set; } = true;
}

internal sealed class OutputEventBody
{
    public string? Category { get; set; }

    public string Output { get; set; } = "";
}

internal sealed class BreakpointEventBody
{
    public string Reason { get; set; } = "";

    public DapBreakpoint Breakpoint { get; set; } = new();
}

internal sealed class EmptyBody;

/// <summary>The serializer of the protocol's messages: generated at build time, so it needs no reflection (the runtime is published with NativeAOT).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(DapMessage))]
[JsonSerializable(typeof(InitializeArguments))]
[JsonSerializable(typeof(Capabilities))]
[JsonSerializable(typeof(SetBreakpointsArguments))]
[JsonSerializable(typeof(SetBreakpointsBody))]
[JsonSerializable(typeof(SetExceptionBreakpointsArguments))]
[JsonSerializable(typeof(ThreadsBody))]
[JsonSerializable(typeof(ThreadArguments))]
[JsonSerializable(typeof(StackTraceArguments))]
[JsonSerializable(typeof(StackTraceBody))]
[JsonSerializable(typeof(ScopesArguments))]
[JsonSerializable(typeof(ScopesBody))]
[JsonSerializable(typeof(VariablesArguments))]
[JsonSerializable(typeof(VariablesBody))]
[JsonSerializable(typeof(EvaluateArguments))]
[JsonSerializable(typeof(EvaluateBody))]
[JsonSerializable(typeof(SetVariableArguments))]
[JsonSerializable(typeof(SetVariableBody))]
[JsonSerializable(typeof(ContinueBody))]
[JsonSerializable(typeof(DisconnectArguments))]
[JsonSerializable(typeof(SourceArguments))]
[JsonSerializable(typeof(SourceBody))]
[JsonSerializable(typeof(ExceptionInfoBody))]
[JsonSerializable(typeof(StoppedEventBody))]
[JsonSerializable(typeof(ContinuedEventBody))]
[JsonSerializable(typeof(OutputEventBody))]
[JsonSerializable(typeof(BreakpointEventBody))]
[JsonSerializable(typeof(EmptyBody))]
internal sealed partial class DapJson : JsonSerializerContext;
