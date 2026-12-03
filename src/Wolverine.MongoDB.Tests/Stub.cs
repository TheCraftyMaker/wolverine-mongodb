using System.Reflection;

namespace Wolverine.MongoDB.Tests;

/// <summary>
/// A stand-in for an interface that answers only the members a test sets up and throws for any other.
/// </summary>
internal class Stub<T> : DispatchProxy where T : class
{
    public readonly Dictionary<string, Func<object?[]?, object?>> Members = new();

    protected override object? Invoke(MethodInfo? method, object?[]? args)
        => Members.TryGetValue(method!.Name, out var member) ? member(args) : throw new NotSupportedException(method.Name);

    public static (T Proxy, Stub<T> Stub) Create()
    {
        var proxy = Create<T, Stub<T>>();
        return (proxy, (Stub<T>)(object)proxy);
    }
}
