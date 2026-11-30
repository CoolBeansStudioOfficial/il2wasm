using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

public interface IClock { int Now { get; } }
public class FixedClock : IClock { public int Now => 42; }

public interface IRepo<T> { string Name { get; } }
public class Repo<T> : IRepo<T> { public string Name => typeof(T).Name + "Repo"; }

public interface IPlugin { string Id { get; } }
public class PluginA : IPlugin { public string Id => "A"; }
public class PluginB : IPlugin { public string Id => "B"; }

public static class Trace { public static List<string> Log = new List<string>(); }

public class Scoped : IDisposable
{
    static int s_next;
    public int Id = ++s_next;
    public void Dispose() { Trace.Log.Add("dispose scoped " + Id); }
}

public class Transient : IDisposable, IAsyncDisposable
{
    public void Dispose() { Trace.Log.Add("dispose transient"); }
    public ValueTask DisposeAsync() { Trace.Log.Add("async dispose transient"); return default; }
}

public class Service
{
    public IClock Clock; public IRepo<string> Repo; public IEnumerable<IPlugin> Plugins; public Scoped Scope; public ILogger<Service> Logger;
    public Service(IClock clock, IRepo<string> repo, IEnumerable<IPlugin> plugins, Scoped scope, ILogger<Service> logger) { Clock = clock; Repo = repo; Plugins = plugins; Scope = scope; Logger = logger; }
    public string Describe() => Clock.Now + ":" + Repo.Name + ":" + string.Join("", Plugins.Select(p => p.Id)) + ":" + Scope.Id;
}

public class MultiCtor
{
    public string Which;
    public MultiCtor() { Which = "default"; }
    public MultiCtor(IClock c) { Which = "clock" + c.Now; }
    public MultiCtor(IClock c, IPlugin p) { Which = "clock+plugin" + p.Id; }
}

public class Captured : ILoggerProvider, ILogger
{
    public List<string> Entries = new List<string>();
    public ILogger CreateLogger(string categoryName) { return new Cat(this, categoryName); }
    public void Dispose() { Entries.Add("provider disposed"); }
    public IDisposable BeginScope<TState>(TState state) => null;
    public bool IsEnabled(LogLevel l) => true;
    public void Log<TState>(LogLevel l, EventId id, TState state, Exception ex, Func<TState, Exception, string> f) { }

    sealed class Cat : ILogger
    {
        readonly Captured _p; readonly string _c; static readonly List<string> s_scopes = new List<string>();
        public Cat(Captured p, string c) { _p = p; _c = c; }
        public IDisposable BeginScope<TState>(TState state) { s_scopes.Add(state.ToString()); return new Pop(); }
        sealed class Pop : IDisposable { public void Dispose() { s_scopes.RemoveAt(s_scopes.Count - 1); } }
        public bool IsEnabled(LogLevel l) => l != LogLevel.Trace;
        public void Log<TState>(LogLevel l, EventId id, TState state, Exception ex, Func<TState, Exception, string> f)
        {
            if (!IsEnabled(l)) return;
            string props = state is IEnumerable<KeyValuePair<string, object>> kv ? string.Join(",", kv.Select(p => p.Key + "=" + p.Value)) : "";
            _p.Entries.Add(l + "|" + _c + "|" + id.Id + ":" + id.Name + "|" + f(state, ex) + "|" + props + "|" + (ex == null ? "" : ex.GetType().Name + ":" + ex.Message) + "|scopes=" + string.Join(">", s_scopes));
        }
    }
}

static class Program
{
    static void Main()
    {
        var cap = new Captured();
        var services = new ServiceCollection();
        services.AddSingleton<IClock, FixedClock>();
        services.AddScoped<Scoped>();
        services.AddTransient<Transient>();
        services.AddSingleton(typeof(IRepo<>), typeof(Repo<>));
        services.AddSingleton<IPlugin, PluginA>();
        services.AddSingleton<IPlugin>(sp => new PluginB());
        services.AddScoped<Service>();
        services.AddTransient<MultiCtor>();
        services.AddKeyedSingleton<IPlugin, PluginB>("b");
        services.AddLogging(b => { b.SetMinimumLevel(LogLevel.Debug); b.AddProvider(cap); });

        using (var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }))
        {
            Console.WriteLine(provider.GetRequiredService<IClock>().Now + " " + provider.GetRequiredService<IRepo<Uri>>().Name + " " + provider.GetServices<IPlugin>().Count() + " " + provider.GetRequiredKeyedService<IPlugin>("b").Id);
            Console.WriteLine(ReferenceEquals(provider.GetService<IClock>(), provider.GetService<IClock>()) + " " + (provider.GetService<IRepo<Uri>>() == provider.GetService<IRepo<Uri>>()) + " " + (provider.GetService<IRepo<Uri>>() == provider.GetService<IRepo<Exception>>()));
            Console.WriteLine(provider.GetRequiredService<MultiCtor>().Which);
            Console.WriteLine(provider.GetService<IDisposable>() == null);
            try { provider.GetRequiredService<Service>(); } catch (InvalidOperationException e) { Console.WriteLine("scope validation: " + e.Message.Substring(0, 40)); }

            for (int i = 0; i < 2; i++)
            {
                using (var scope = provider.CreateScope())
                {
                    var s1 = scope.ServiceProvider.GetRequiredService<Service>();
                    var s2 = scope.ServiceProvider.GetRequiredService<Service>();
                    Console.WriteLine(s1.Describe() + " " + (s1 == s2) + " " + (s1.Scope == scope.ServiceProvider.GetRequiredService<Scoped>()));
                    var t1 = scope.ServiceProvider.GetRequiredService<Transient>();
                    var t2 = scope.ServiceProvider.GetRequiredService<Transient>();
                    Console.WriteLine(t1 != t2);
                    s1.Logger.LogInformation("hello {Name} you are {Age}", "bob", 7);
                    using (s1.Logger.BeginScope("outer"))
                    using (s1.Logger.BeginScope("inner {X}", 5))
                    {
                        s1.Logger.LogWarning(new EventId(9, "Nine"), new InvalidOperationException("boom"), "failed {Op}", "save");
                        s1.Logger.LogTrace("hidden");
                    }
                    s1.Logger.LogDebug("literal {{braces}} and {0}", 1);
                }
            }

            var factory = provider.GetRequiredService<ILoggerFactory>();
            var l2 = factory.CreateLogger("Manual.Category");
            l2.LogError("{A} {B} {A}", 1, "two", 3);
            l2.Log(LogLevel.Critical, "no args");
            Console.WriteLine(provider.GetRequiredService<ILogger<List<string>>>() != null);
        }

        foreach (var e in Trace.Log) Console.WriteLine(e);
        foreach (var e in cap.Entries) Console.WriteLine(e);

        try { new ServiceCollection().AddSingleton<Service>().BuildServiceProvider(true).GetRequiredService<Service>(); }
        catch (InvalidOperationException e) { Console.WriteLine("missing: " + e.Message.Substring(0, 60)); }
        try { var c = new ServiceCollection(); c.AddTransient<Cyc1>(); c.AddTransient<Cyc2>(); c.BuildServiceProvider().GetRequiredService<Cyc1>(); }
        catch (InvalidOperationException e) { Console.WriteLine("cycle: " + e.Message.Substring(0, 40)); }
        var removed = new ServiceCollection(); removed.AddSingleton<IClock, FixedClock>(); removed.RemoveAll<IClock>(); Console.WriteLine(removed.Count);
    }
}

public class Cyc1 { public Cyc1(Cyc2 c) { } }
public class Cyc2 { public Cyc2(Cyc1 c) { } }

public static class Ext
{
    public static void RemoveAll<T>(this IServiceCollection c) { for (int i = c.Count - 1; i >= 0; i--) if (c[i].ServiceType == typeof(T)) c.RemoveAt(i); }
}
