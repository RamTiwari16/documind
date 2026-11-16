using System.Reflection;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Abstractions.Pipeline;
using DocuMind.Application.Chats;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.Application;

public static class DependencyInjection
{
    // Handler interface -> the decorator that adds authorization and validation in front of it.
    private static readonly Dictionary<Type, Type> Guards = new()
    {
        [typeof(ICommandHandler<>)] = typeof(GuardedCommandHandler<>),
        [typeof(ICommandHandler<,>)] = typeof(GuardedCommandHandler<,>),
        [typeof(IQueryHandler<,>)] = typeof(GuardedQueryHandler<,>),
        [typeof(IStreamHandler<,>)] = typeof(GuardedStreamHandler<,>),
    };

    /// <summary>
    /// The use cases of this assembly, and the services they are built from that live here too (the chat's stream processor), so
    /// this call alone is enough to resolve every handler once the ports (the database, the AI client, the other modules'
    /// contracts, the clock) are registered.
    /// </summary>
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddScoped<ChatStreamProcessor>();
        return services.AddHandlersFromAssembly(typeof(DependencyInjection).Assembly);
    }

    /// <summary>
    /// Registers every handler behind its interface, wrapped in the authorization + validation decorator, and every
    /// FluentValidation validator. Callers must also register <c>ICurrentUser</c>.
    /// </summary>
    public static IServiceCollection AddHandlersFromAssembly(this IServiceCollection services, Assembly assembly)
    {
        var concreteTypes = assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false })
            .ToArray();

        foreach (var type in concreteTypes)
        {
            var handlerInterfaces = type.GetInterfaces()
                .Where(i => i.IsGenericType && Guards.ContainsKey(i.GetGenericTypeDefinition()))
                .ToArray();

            foreach (var serviceType in handlerInterfaces)
            {
                var concrete = type;
                var guard = Guards[serviceType.GetGenericTypeDefinition()].MakeGenericType(serviceType.GetGenericArguments());
                // The concrete handler is built here and is NOT registered as a service, so nothing can inject it and skip the guard.
                services.AddScoped(serviceType, provider =>
                    ActivatorUtilities.CreateInstance(provider, guard, ActivatorUtilities.CreateInstance(provider, concrete)));
            }

            foreach (var validatorInterface in type.GetInterfaces()
                .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IValidator<>)))
            {
                services.AddScoped(validatorInterface, type);
            }
        }

        return services;
    }
}
