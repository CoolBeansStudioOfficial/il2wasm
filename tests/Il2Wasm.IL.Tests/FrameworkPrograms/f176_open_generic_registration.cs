// A container resolving `IRepo<string>` from an open registration (`IRepo<>` to `Repo<>`): the implementation type is made at run time by
// MakeGenericType over the argument of the service type asked for, and created by reflection (what Microsoft.Extensions.DependencyInjection does).
using System;
using System.Collections.Generic;
using System.Linq;

interface IRepo<T> { string Name { get; } }
sealed class Repo<T> : IRepo<T> { public string Name => typeof(T).Name + "Repo"; }
interface IHandler<TIn, TOut> { string Handle(TIn x); }
sealed class Handler<TIn, TOut> : IHandler<TIn, TOut> { public string Handle(TIn x) => typeof(TIn).Name + "->" + typeof(TOut).Name; }
sealed class Item { }
sealed class Order { }

sealed class Container
{
    readonly Dictionary<Type, Type> _open = new();
    public void AddOpen(Type service, Type impl) => _open[service] = impl;

    public object Resolve(Type service)
    {
        if (service.IsGenericType && _open.TryGetValue(service.GetGenericTypeDefinition(), out var impl))
            return Activator.CreateInstance(impl.MakeGenericType(service.GenericTypeArguments))!;
        throw new InvalidOperationException("no " + service);
    }

    public T Resolve<T>() => (T)Resolve(typeof(T));
}

static class Program
{
    static void Main()
    {
        var c = new Container();
        c.AddOpen(typeof(IRepo<>), typeof(Repo<>));
        c.AddOpen(typeof(IHandler<,>), typeof(Handler<,>));
        Console.WriteLine(c.Resolve<IRepo<string>>().Name);
        Console.WriteLine(c.Resolve<IRepo<Item>>().Name);
        Console.WriteLine(c.Resolve<IRepo<Order>>().Name);
        Console.WriteLine(c.Resolve<IHandler<Item, Order>>().Handle(new Item()));
        var o = c.Resolve(typeof(IRepo<Item>));
        Console.WriteLine(o.GetType().Name + " " + o.GetType().GetGenericArguments()[0].Name + " " + (o is IRepo<Item>) + " " + (o is IRepo<Order>));
        try { c.Resolve(typeof(IComparable<string>)); } catch (InvalidOperationException e) { Console.WriteLine("missing " + e.Message.Length); }
    }
}
