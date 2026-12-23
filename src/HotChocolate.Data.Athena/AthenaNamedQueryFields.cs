using System.Text.RegularExpressions;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena
{
    /// <summary>Makes the query of a declared named query inside a resolver (API-27).</summary>
    public static class AthenaNamedQueryContextExtensions
    {
        /// <summary>
        /// Creates a query over the text of a named query of Athena that the server declared (<see cref="AthenaOptions.NamedQueries"/>):
        /// everything <see cref="AthenaResolverContextExtensions.AthenaSql{T}"/> does with a <c>SELECT</c> of the server, with the text read from
        /// Athena, checked and kept for a while (<see cref="IAthenaNamedQueries"/>). The columns of the text are the columns of
        /// <typeparamref name="T"/>.
        /// </summary>
        /// <param name="context">The resolver context.</param>
        /// <param name="name">The name of a declaration of <see cref="AthenaOptions.NamedQueries"/>.</param>
        /// <param name="cancellationToken">Stops the wait for the text.</param>
        /// <exception cref="InvalidOperationException">The name is not declared.</exception>
        /// <exception cref="GraphQLException">The named query is not found, was changed, or is not a query the gateway may run.</exception>
        public static async Task<AthenaPrestoExecutable<T>> AthenaNamedQueryAsync<T>(
            this IResolverContext context,
            string name,
            CancellationToken cancellationToken = default)
            where T : class
        {
            ArgumentNullException.ThrowIfNull(context);

            AthenaNamedQueryText text;

            try
            {
                text = await context.Services.GetRequiredService<IAthenaNamedQueries>().GetAsync(name, cancellationToken);
            }
            catch (GraphQLException ex)
            {
                AthenaResolverContextExtensions.RecordRefusal(context, typeof(T), $"named query \"{name}\"", ex);
                throw;
            }

            return context.AthenaSql<T>(text.Sql);
        }
    }

    internal static partial class AthenaNamedQueryFields
    {
        // The key a declaration has in the options is the name of the code, free of the rules of a GraphQL name.
        [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
        public static partial Regex ValidFieldName();

        public static void Configure<T>(IObjectTypeDescriptor descriptor, string field, string namedQuery, AthenaFieldOptions options, string? description)
            where T : class
        {
            var shape = descriptor.Field(field).Description(description);

            // The arguments, the paging, the filter and the order of any field of Athena; the table is not known, the text is.
            AthenaFieldBuilder.Apply<T>(shape, options, table: null);

            switch (options.Kind)
            {
                case AthenaFieldKind.List:
                    shape.Type(typeof(NonNullType<>).MakeGenericType(
                        typeof(ListType<>).MakeGenericType(typeof(NonNullType<>).MakeGenericType(AthenaFieldBuilder.SchemaTypeOf(typeof(T))))));
                    shape.Resolve(async context => await (await context.AthenaNamedQueryAsync<T>(namedQuery, context.RequestAborted)).ToListAsync(context.RequestAborted));
                    break;

                case AthenaFieldKind.Page:
                    shape.Resolve(async context => await (await context.AthenaNamedQueryAsync<T>(namedQuery, context.RequestAborted)).ToCollectionSegmentAsync(context, context.RequestAborted));
                    break;

                default:
                    shape.Resolve(async context => await (await context.AthenaNamedQueryAsync<T>(namedQuery, context.RequestAborted)).ToConnectionAsync(context, context.RequestAborted));
                    break;
            }
        }

        // A type extension named Query does nothing when the query type of the schema has another name.
        public static void Verify(HotChocolate.ISchemaDefinition schema, string field, Type entity)
        {
            if (!schema.QueryType.Fields.ContainsName(field))
            {
                throw new InvalidOperationException(
                    $"AddAthenaNamedQuery<{entity.Name}>(\"{field}\") did not add the field to the query type, which is named `{schema.QueryType.Name}`: "
                    + "the field goes to the type named `Query`. Name your query type so: AddQueryType(d => d.Name(OperationTypeNames.Query)), or [GraphQLName(\"Query\")] on its class.");
            }
        }
    }
}

namespace Microsoft.Extensions.DependencyInjection
{
    using HotChocolate.Data.Athena;

    /// <summary>Declares the named queries of Athena the gateway may run, and puts one on the schema as a field (API-27).</summary>
    public static class AthenaNamedQueryServiceExtensions
    {
        /// <summary>
        /// Declares a named query of Athena the gateway may run: <see cref="AthenaOptions.NamedQueries"/>. The gateway reads no other named
        /// query. The text is read through the calls of the gateway to the API, checked as every statement is (one query,
        /// the sources, the limits), and run as a statement of the gateway; <see cref="IAthenaNamedQueries"/> gives it to code that wants
        /// to run it itself. Calling it twice for a name changes the same declaration.
        /// </summary>
        /// <param name="services">The services.</param>
        /// <param name="name">
        /// The name the server gives the declaration. It is the name of the named query in Athena unless <paramref name="configure"/> sets
        /// <see cref="AthenaNamedQueryOptions.Name"/> or <see cref="AthenaNamedQueryOptions.Id"/>.
        /// </param>
        /// <param name="configure">Says which named query it is, what its text may read and which text is approved.</param>
        public static IServiceCollection AddAthenaNamedQuery(
            this IServiceCollection services,
            string name,
            Action<AthenaNamedQueryOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);

            services.Configure<AthenaOptions>(options =>
            {
                if (!options.NamedQueries.TryGetValue(name, out var declaration))
                {
                    options.NamedQueries.Add(name, declaration = new AthenaNamedQueryOptions());
                }

                configure?.Invoke(declaration);
            });

            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AthenaOptions>, AthenaNamedQueryOptionsValidator>());
            services.TryAddSingleton(sp => new AthenaNamedQueryStore(
                sp.GetRequiredService<IAthenaQueryRunner>(),
                sp.GetRequiredService<IOptions<AthenaOptions>>(),
                sp.GetService<TimeProvider>(),
                sp.GetService<Microsoft.Extensions.Logging.ILogger<AthenaNamedQueryStore>>()));

            // Made with the scope of the GraphQL request, like the other services that read from Athena.
            services.TryAddScoped<IAthenaNamedQueries>(sp => ActivatorUtilities.CreateInstance<AthenaNamedQueries>(sp, sp.GetRequiredService<AthenaScopeLink>().Scope));

            return services;
        }

        /// <summary>
        /// Declares a named query of Athena (<see cref="AddAthenaNamedQuery(IServiceCollection, string, Action{AthenaNamedQueryOptions}?)"/>)
        /// and gives the query type of the schema a field that returns its rows as <typeparamref name="T"/> (API-27). The columns of the text
        /// are the columns of <typeparamref name="T"/>; what the client asks for goes on top of the text as it goes on top of a table: the
        /// fields, <c>where</c>, <c>order</c> and the pages. The field has no argument for the named query: a client cannot name
        /// another one, and the text takes no parameters. The rules of the library work on it as on the field of any entity: the rights to
        /// the columns, masks, row filters, the checks of the partitions the entity declares and every limit.
        /// The field goes to the type named <c>Query</c> (<c>AddQueryType(d =&gt; d.Name(OperationTypeNames.Query))</c>).
        /// </summary>
        /// <param name="builder">The schema builder.</param>
        /// <param name="field">The name of the field.</param>
        /// <param name="namedQuery">The name of the declaration, see <see cref="AddAthenaNamedQuery(IServiceCollection, string, Action{AthenaNamedQueryOptions}?)"/>.</param>
        /// <param name="declare">Says which named query it is, what its text may read and which text is approved.</param>
        /// <param name="configure">Chooses what the field returns, a list, a page or a connection, and its arguments.</param>
        /// <param name="description">The description of the field.</param>
        public static IRequestExecutorBuilder AddAthenaNamedQuery<T>(
            this IRequestExecutorBuilder builder,
            string field,
            string namedQuery,
            Action<AthenaNamedQueryOptions>? declare = null,
            Action<AthenaFieldOptions>? configure = null,
            string? description = null)
            where T : class
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentException.ThrowIfNullOrWhiteSpace(field);
            ArgumentException.ThrowIfNullOrWhiteSpace(namedQuery);

            if (!AthenaNamedQueryFields.ValidFieldName().IsMatch(field))
            {
                throw new ArgumentException($"`{field}` is not a name of a GraphQL field: letters, digits and `_`, not starting with a digit.", nameof(field));
            }

            var options = new AthenaFieldOptions();
            configure?.Invoke(options);

            if (options.Kind == AthenaFieldKind.Connection && AthenaEntityMap.For<T>().Keys.Count == 0)
            {
                throw new InvalidOperationException(
                    $"`{typeof(T).Name}` has no key for a connection: mark a property with [AthenaKey] or name it `Id`.");
            }

            builder.Services.AddAthenaNamedQuery(namedQuery, declare);

            return builder
                .AddTypeExtension(new ObjectTypeExtension(descriptor =>
                {
                    descriptor.Name(OperationTypeNames.Query);
                    AthenaNamedQueryFields.Configure<T>(descriptor, field, namedQuery, options, description);
                }))
                .ConfigureOnRequestExecutorCreated(executor => AthenaNamedQueryFields.Verify(executor.Schema, field, typeof(T)));
        }
    }
}
