using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace PgYeet.Tests;

public sealed class PublicApiTests
{
    [Fact]
    public void Stable_surface_contains_only_the_extension_api()
    {
        var type = typeof(PgYeetExtensions);

        Assert.Equal(new[] { type }, type.Assembly.GetExportedTypes());
        Assert.Equal("PgYeet.PgYeetExtensions", type.FullName);
        Assert.True(type.IsClass && type.IsPublic && type.IsAbstract && type.IsSealed);
        Assert.False(type.IsGenericType);
    }

    [Fact]
    public void YeetAsync_is_the_only_public_operation_and_has_the_stable_signature()
    {
        var method = Assert.IsAssignableFrom<MethodInfo>(Assert.Single(typeof(PgYeetExtensions)
            .GetMembers(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)));

        Assert.Equal(nameof(PgYeetExtensions.YeetAsync), method.Name);
        Assert.True(method.IsStatic);
        Assert.True(method.IsDefined(typeof(ExtensionAttribute), inherit: false));
        Assert.True(method.IsGenericMethodDefinition);
        Assert.Equal(typeof(Task<int>), method.ReturnType);

        var entityType = Assert.Single(method.GetGenericArguments());
        Assert.Equal("T", entityType.Name);
        Assert.Equal(GenericParameterAttributes.ReferenceTypeConstraint, entityType.GenericParameterAttributes);
        Assert.Empty(entityType.GetGenericParameterConstraints());

        var parameters = method.GetParameters();

        Assert.Equal(
            new[] { "dbSet", "entities", "returnGeneratedKeys", "ct" },
            parameters.Select(parameter => parameter.Name));

        Assert.Equal(
            new[]
            {
                typeof(DbSet<>).MakeGenericType(entityType),
                typeof(IEnumerable<>).MakeGenericType(entityType),
                typeof(bool),
                typeof(CancellationToken),
            },
            parameters.Select(parameter => parameter.ParameterType));

        foreach (var parameter in parameters.Take(2))
        {
            Assert.False(parameter.IsOptional);
            Assert.False(parameter.HasDefaultValue);
        }

        Assert.True(parameters[2].IsOptional);
        Assert.True(parameters[2].HasDefaultValue);
        Assert.Equal(true, parameters[2].DefaultValue);
        Assert.True(parameters[3].IsOptional);
        Assert.True(parameters[3].HasDefaultValue);
        // The default CancellationToken is represented by a null constant in parameter metadata.
        Assert.Null(parameters[3].DefaultValue);
    }
}
