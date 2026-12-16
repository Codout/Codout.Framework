using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentNHibernate.Cfg;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using NHibernate;
using NHibernate.Cfg;
using NHibernate.Tool.hbm2ddl;

namespace Codout.Framework.NH;

/// <summary>
/// Provedor end-to-end para criar, expor e gerenciar o ciclo de vida do ISessionFactory.
/// Encapsula a inicialização preguiçosa, scan de assemblies configurados e descarte seguro do ISessionFactory.
/// </summary>
public class SessionFactoryProvider : IHostedService, IDisposable
{
    private readonly IConfiguration _configuration;
    private readonly Lazy<ISessionFactory> _factory;
    private readonly object _closeLock = new();
    private bool _closed;

    /// <summary>
    /// Instância preguiçosa do NHibernate ISessionFactory.
    /// </summary>
    public ISessionFactory Factory => _factory.Value;

    /// <summary>
    /// Constrói o provedor usando IConfiguration para localização do XML e mapeamentos por assembly.
    /// </summary>
    public SessionFactoryProvider(IConfiguration configuration)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _factory = new Lazy<ISessionFactory>(BuildFactory, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>
    /// Obtém a fábrica a partir de hibernate.cfg.xml e classes de mapeamento encontradas nos assemblies configurados.
    /// </summary>
    private ISessionFactory BuildFactory()
    {
        var configFile = _configuration.GetValue<string?>("NHibernate:ConfigFile") ?? "hibernate.cfg.xml";
        var xmlPath = Path.IsPathRooted(configFile)
            ? configFile
            : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, configFile);

        if (!File.Exists(xmlPath))
            throw new FileNotFoundException($"Arquivo NHibernate não encontrado: {xmlPath}");

        var baseCfg = new Configuration().Configure(xmlPath);

        var connectionStringName = baseCfg.Properties[NHibernate.Cfg.Environment.ConnectionStringName];
        if (string.IsNullOrEmpty(connectionStringName))
            throw new InvalidOperationException("Connection string name não encontrada no XML.");

        var connectionString = _configuration.GetConnectionString(connectionStringName);
        if (string.IsNullOrEmpty(connectionString))
            throw new InvalidOperationException($"Connection string '{connectionStringName}' não encontrada em appsettings.json.");

        baseCfg.SetProperty(NHibernate.Cfg.Environment.ConnectionString, connectionString);

        var fluent = Fluently.Configure(baseCfg);

        var assemblyNames = _configuration.GetSection("NHibernate:MappingAssemblies").Get<string[]>();
        var assemblies = assemblyNames!.Select(name => Assembly.Load(new AssemblyName(name))).ToArray();

        foreach (var assembly in assemblies)
            fluent.Mappings(m => m.FluentMappings.AddFromAssembly(assembly));

        // Aqui sim: build da config com mapeamentos aplicados
        var finalCfg = fluent.BuildConfiguration();

        if (_configuration.GetValue<bool>("NHibernate:AutoUpdateSchema"))
            new SchemaUpdate(finalCfg).Execute(useStdOut: true, doUpdate: true);

        return finalCfg.BuildSessionFactory();
    }


    // IHostedService: nenhuma ação na inicialização
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // Fecha a fábrica no shutdown
    public Task StopAsync(CancellationToken cancellationToken)
    {
        CloseFactory();
        return Task.CompletedTask;
    }

#pragma warning disable CA1816 // Dispose original mantido sem GC.SuppressFinalize para preservar o comportamento.
    public void Dispose()
    {
        CloseFactory();
    }

    // O host pode chamar StopAsync duas vezes ao mesmo tempo, e ainda o Dispose. O NHibernate não
    // protege Close() contra chamadas simultâneas: as duas destroem o cache de segundo nível.
    private void CloseFactory()
    {
        lock (_closeLock)
        {
            if (_closed || !_factory.IsValueCreated)
                return;

            _closed = true;
            _factory.Value.Dispose();
        }
    }
#pragma warning restore CA1816
}
