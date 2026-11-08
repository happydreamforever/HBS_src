#if HBS_NATIVE
using System;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using MongoDB.Driver;

namespace UCS.Core.Distribution.Native;

// Reuses every native repository without a second persistence implementation.
// Calls made inside a native frame are bound to its transaction, including
// FindFluent cursors and repository calls made through async methods.
public class NativeMongoProxy : DispatchProxy
{
    private object target;
    private Type contract;
    internal static T Wrap<T>(T target) where T : class
    {
        var proxy = Create<T, NativeMongoProxy>();
        ((NativeMongoProxy)(object)proxy).target = target;
        ((NativeMongoProxy)(object)proxy).contract = typeof(T);
        return proxy;
    }
    private static async System.Threading.Tasks.Task Observe(System.Threading.Tasks.Task task, NativeFrameContext context)
    {
        try { await task.ConfigureAwait(false); } catch (Exception error) { context.Failure = error; throw; }
    }
    private static async System.Threading.Tasks.Task<T> ObserveGeneric<T>(System.Threading.Tasks.Task<T> task, NativeFrameContext context)
    {
        try { return await task.ConfigureAwait(false); } catch (Exception error) { context.Failure = error; throw; }
    }
    protected override object Invoke(MethodInfo method, object[] arguments)
    {
        try
        {
            object result;
            var session = NativeFrameContext.Current?.Session;
            var parameters = method.GetParameters();
            if (session != null && (parameters.Length == 0 || parameters[0].ParameterType != typeof(IClientSessionHandle)))
            {
                MethodInfo candidate = contract.GetMethods().Concat(contract.GetInterfaces().SelectMany(type => type.GetMethods()))
                    .Where(item => item.Name == method.Name && item.GetParameters().Length == parameters.Length + 1
                        && item.GetParameters()[0].ParameterType == typeof(IClientSessionHandle))
                    .Select(item => item.IsGenericMethodDefinition && method.IsGenericMethod ? item.MakeGenericMethod(method.GetGenericArguments()) : item)
                    .FirstOrDefault(item => item.GetParameters().Skip(1).Select(p => p.ParameterType).SequenceEqual(parameters.Select(p => p.ParameterType)));
                result = candidate == null ? method.Invoke(target, arguments) : candidate.Invoke(target, new object[] { session }.Concat(arguments).ToArray());
            }
            else result = method.Invoke(target, arguments);
            Type type = method.ReturnType;
            if (NativeFrameContext.Current != null && typeof(System.Threading.Tasks.Task).IsAssignableFrom(type))
            {
                if (type.IsGenericType)
                    return typeof(NativeMongoProxy).GetMethod(nameof(ObserveGeneric), BindingFlags.NonPublic | BindingFlags.Static)
                        .MakeGenericMethod(type.GetGenericArguments()[0]).Invoke(null, new[] { result, NativeFrameContext.Current });
                return Observe((System.Threading.Tasks.Task)result, NativeFrameContext.Current);
            }
            if (type.IsInterface && type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IMongoCollection<>))
                return typeof(NativeMongoProxy).GetMethod(nameof(Wrap), BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(type).Invoke(null, new[] { result });
            if (type == typeof(IMongoDatabase)) return Wrap((IMongoDatabase)result);
            return result;
        }
        catch (TargetInvocationException error) when (error.InnerException != null)
        {
            if (NativeFrameContext.Current != null) NativeFrameContext.Current.Failure = error.InnerException;
            ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw;
        }
    }
}
#endif
