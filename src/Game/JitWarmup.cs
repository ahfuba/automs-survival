using System.Reflection;
using System.Runtime.CompilerServices;

namespace Automs.Game;

/// <summary>
/// Compiles the game's own code on a background thread at start. .NET compiles each method the
/// first time it runs, on whichever thread runs it: the first tree felled in a session spent tens
/// of milliseconds of its frames compiling the felling, body and sound code. Done ahead, that
/// first time costs what every later one does.
/// </summary>
public static class JitWarmup
{
    public static void Start()
    {
        new Thread(Run) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "JIT warm-up" }.Start();
    }

    private static void Run()
    {
        foreach (var assembly in new[] { typeof(JitWarmup).Assembly, typeof(Core.World.VoxelWorld).Assembly })
        {
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                types = e.Types.OfType<Type>().ToArray();
            }
            foreach (var type in types)
            {
                if (type.ContainsGenericParameters)
                    continue;
                const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
                foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
                {
                    if (method.IsAbstract || method.ContainsGenericParameters || method.GetMethodBody() is null)
                        continue;
                    try
                    {
                        RuntimeHelpers.PrepareMethod(method.MethodHandle);
                    }
                    catch
                    {
                        // Some can't be compiled ahead (they will be on first use, as before).
                    }
                }
            }
        }
    }
}
