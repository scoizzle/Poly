using System.Collections;
using System.Reflection;

using Microsoft.EntityFrameworkCore;

namespace Poly.Tests.TestHelpers;

/// <summary>Reflection over the generated internal entities and public/internal methods in an <see cref="EfModel"/>.</summary>
public static class GeneratedEntity {
    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static Type Type(EfModel model, string entityName) =>
        model.Assembly.GetTypes().Single(type => type.Name == entityName
            && !string.Equals(type.Namespace, "Poly.Runtime", StringComparison.Ordinal));

    public static object Create(EfModel model, string entityName, params (string Name, object? Value)[] arguments) {
        var type = Type(model, entityName);
        var create = type.GetMethods(AnyStatic)
            .Where(method => method.Name == "Create")
            .OrderByDescending(method => method.GetParameters().Length)
            .First();
        var parameters = create.GetParameters();
        var result = create.Invoke(null, Bind(parameters, model.Db, arguments))!;
        RequireSuccess(result, $"{entityName}.Create");
        var created = result.GetType().GetProperty("Value")!.GetValue(result)!;
        foreach (var (name, value) in arguments) {
            if (value is null
                || parameters.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                continue;
            ApplyExtra(created, name, value);
        }
        return created;
    }

    private static void ApplyExtra(object instance, string name, object value) {
        var type = instance.GetType();
        var attachName = "Attach" + char.ToUpperInvariant(name[0]) + name[1..];
        var attach = type.GetMethods(AnyInstance)
            .FirstOrDefault(method => method.Name == attachName && method.GetParameters().Length == 1);
        var items = value is IEnumerable and not string
            ? ((IEnumerable)value).Cast<object?>().ToArray()
            : [value];
        if (attach is null) {
            var property = type.GetProperty(name, AnyInstance | BindingFlags.IgnoreCase);
            var setter = property?.GetSetMethod(nonPublic: true);
            if (setter is not null)
                setter.Invoke(instance, [value]);
            return;
        }
        var parameterType = attach.GetParameters()[0].ParameterType;
        foreach (var item in items) {
            if (item is null)
                continue;
            var applied = attach.Invoke(instance, [PrintedSupport.AdaptArgument(parameterType, item)]);
            if (applied is not null)
                RequireSuccess(applied, $"{type.Name}.{attachName}");
        }
    }

    public static object Invoke(EfModel model, object entity, string actionName,
        params (string Name, object? Value)[] arguments) {
        var result = InvokeResult(model, entity, actionName, arguments);
        RequireSuccess(result, $"{entity.GetType().Name}.{actionName}");
        return result;
    }

    public static object InvokeResult(EfModel model, object entity, string actionName,
        params (string Name, object? Value)[] arguments) {
        var action = entity.GetType().GetMethods(AnyInstance)
            .Where(method => method.Name == actionName)
            .OrderByDescending(method => method.GetParameters().Length)
            .First();
        return action.Invoke(entity, Bind(action.GetParameters(), model.Db, arguments))!;
    }

    public static object? Property(object entity, string name) =>
        (entity.GetType().GetProperty(name, AnyInstance)
            ?? entity.GetType().GetProperties(AnyInstance).FirstOrDefault(property =>
                string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"Type '{entity.GetType().Name}' has no property '{name}'."))
        .GetValue(entity);

    public static void InitializeSubscriptions(object entity) =>
        entity.GetType().GetMethod("InitializeSubscriptions", AnyInstance)!.Invoke(entity, null);

    public static IReadOnlyList<object> LoadAll(EfModel model, DbContext db, string entityName) =>
        ((IEnumerable)Set(model, db, Type(model, entityName))).Cast<object>().ToList();

    public static object LoadSingle(EfModel model, DbContext db, string entityName) =>
        ((IEnumerable)Set(model, db, Type(model, entityName))).Cast<object>().Single();

    public static object Find(EfModel model, DbContext db, string entityName, int id) =>
        db.Find(Type(model, entityName), id)
        ?? throw new InvalidOperationException($"No {entityName} row with shadow Id {id}.");

    public static object LoadWithInclude(EfModel model, DbContext db, string entityName, string navigation) =>
        LoadAllWithInclude(model, db, entityName, navigation).Single();

    public static IReadOnlyList<object> LoadAllWithInclude(EfModel model, DbContext db, string entityName, string navigation) =>
        LoadAllWithInclude(model, db, entityName, navigation, noTracking: false);

    /// <summary>Loads one entity with one or more include paths (dotted paths such as <c>Lines.Product</c>).</summary>
    public static object LoadWithIncludeChain(EfModel model, DbContext db, string entityName, params string[] includes) {
        var entityType = Type(model, entityName);
        object query = Set(model, db, entityType);
        var include = typeof(EntityFrameworkQueryableExtensions).GetMethods(BindingFlags.Static | BindingFlags.Public)
            .Single(method => method.Name == "Include" && method.IsGenericMethodDefinition
                && method.GetParameters().Length == 2
                && method.GetParameters()[1].ParameterType == typeof(string))
            .MakeGenericMethod(entityType);
        foreach (var path in includes)
            query = include.Invoke(null, [query, path])!;
        return ((IEnumerable)query).Cast<object>().Single();
    }

    public static object LoadWithIncludeNoTracking(EfModel model, DbContext db, string entityName, string navigation) =>
        LoadAllWithIncludeNoTracking(model, db, entityName, navigation).Single();

    public static IReadOnlyList<object> LoadAllWithIncludeNoTracking(EfModel model, DbContext db, string entityName, string navigation) =>
        LoadAllWithInclude(model, db, entityName, navigation, noTracking: true);

    private static IReadOnlyList<object> LoadAllWithInclude(
        EfModel model, DbContext db, string entityName, string navigation, bool noTracking) {
        var entityType = Type(model, entityName);
        var set = Set(model, db, entityType);
        var include = typeof(EntityFrameworkQueryableExtensions).GetMethods(BindingFlags.Static | BindingFlags.Public)
            .Single(method => method.Name == "Include" && method.IsGenericMethodDefinition
                && method.GetParameters().Length == 2
                && method.GetParameters()[1].ParameterType == typeof(string))
            .MakeGenericMethod(entityType);
        var query = include.Invoke(null, [set, navigation])!;
        if (noTracking) {
            var asNoTracking = typeof(EntityFrameworkQueryableExtensions).GetMethods(BindingFlags.Static | BindingFlags.Public)
                .Single(method => method.Name == "AsNoTracking" && method.IsGenericMethodDefinition
                    && method.GetParameters().Length == 1)
                .MakeGenericMethod(entityType);
            query = asNoTracking.Invoke(null, [query])!;
        }
        return ((IEnumerable)query).Cast<object>().ToList();
    }

    private static object Set(EfModel model, DbContext db, Type entityType) =>
        typeof(DbContext).GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Single(method => method.Name == "Set" && method.IsGenericMethodDefinition
                && method.GetGenericArguments().Length == 1 && method.GetParameters().Length == 0)
            .MakeGenericMethod(entityType)
            .Invoke(db, null)!;

    private static object?[] Bind(ParameterInfo[] parameters, object? db,
        (string Name, object? Value)[] arguments) {
        var values = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++) {
            var parameter = parameters[i];
            var argument = arguments.FirstOrDefault(a =>
                string.Equals(a.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
            if (argument.Name is not null) {
                values[i] = argument.Value;
                continue;
            }
            if (db is not null && parameter.ParameterType.IsInstanceOfType(db)) {
                values[i] = db;
                continue;
            }
            if (parameter.HasDefaultValue) {
                values[i] = parameter.DefaultValue;
                continue;
            }
            values[i] = null;
        }
        return values;
    }

    private static void RequireSuccess(object result, string call) {
        if (result.GetType().GetProperty("IsSuccess")?.GetValue(result) is true)
            return;
        var message = result.GetType().GetProperty("ErrorMessage")?.GetValue(result) as string;
        throw new InvalidOperationException($"{call} failed: {message}");
    }
}
