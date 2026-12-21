using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System;
using System.Text.Json;
using Soenneker.Json.OptionsCollection;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Documents.Document;
using Soenneker.Dtos.IdNamePair;
using Soenneker.Enums.JsonOptions;
using Soenneker.Extensions.Enumerable;
using Soenneker.Extensions.ValueTask;
using Soenneker.Utils.Json;
using Soenneker.Utils.Method;
using Soenneker.Zelos.Abstract;
using Soenneker.Zelos.Container.Util.Abstract;
using Soenneker.Zelos.Repository.Abstract;

namespace Soenneker.Zelos.Repository;

public class ZelosRepository<TDocument> : IZelosRepository<TDocument> where TDocument : Document
{

    private static readonly Action<ILogger, string, string, Exception?> _deleteAllLog =
        LoggerMessage.Define<string, string>(LogLevel.Warning, default, "-- ZELOS: {method} ({type}) ");

    private static readonly Action<ILogger, string, string, Exception?> _queryLog =
        LoggerMessage.Define<string, string>(LogLevel.Debug, default, "-- ZELOS: {method} ({type})");
    private static readonly Action<ILogger, string, string, string, Exception?> _readLog =
        LoggerMessage.Define<string, string, string>(LogLevel.Debug, default, "-- ZELOS: {method} ({type}): {id}");
    private static readonly Action<ILogger, string, string, string?, Exception?> _writeLog =
        LoggerMessage.Define<string, string, string?>(LogLevel.Debug, default, "-- ZELOS: {method} ({type}): {document}");
    private static readonly Action<ILogger, string, string, Exception?> _batchLog =
        LoggerMessage.Define<string, string>(LogLevel.Debug, default, "-- COSMOS: {method} ({type})");

    private readonly JsonSerializerOptions _jsonOptions;

    private JsonTypeInfo<TDocument>? _documentTypeInfo;

    private JsonTypeInfo<TDocument> DocumentTypeInfo => _jsonOptions.IsReadOnly
        ? _documentTypeInfo ??= GetJsonTypeInfo<TDocument>()
        : GetJsonTypeInfo<TDocument>();

    private JsonTypeInfo<TJson> GetJsonTypeInfo<TJson>() =>
        (JsonTypeInfo<TJson>)_jsonOptions.GetTypeInfo(typeof(TJson));

    private readonly IZelosContainerUtil _zelosContainerUtil;

    protected ILogger<ZelosRepository<TDocument>> Logger { get; }

    private readonly bool _log;

    protected string ContainerName { get; set; }

    protected string DatabaseFilePath { get; set; }

    [RequiresUnreferencedCode("The legacy serializer uses reflection. Supply a generated JsonSerializerContext instead.")]
    [RequiresDynamicCode("The legacy serializer may require runtime code generation. Supply a generated JsonSerializerContext instead.")]
    public ZelosRepository(IConfiguration config, ILogger<ZelosRepository<TDocument>> logger, IZelosContainerUtil zelosContainerUtil)
        : this(config, logger, zelosContainerUtil, JsonOptionsCollection.WebOptions)
    {
    }

    public ZelosRepository(IConfiguration config, ILogger<ZelosRepository<TDocument>> logger, IZelosContainerUtil zelosContainerUtil, JsonSerializerContext jsonContext)
        : this(config, logger, zelosContainerUtil, (jsonContext ?? throw new ArgumentNullException(nameof(jsonContext))).Options)
    {
    }

    private ZelosRepository(IConfiguration config, ILogger<ZelosRepository<TDocument>> logger, IZelosContainerUtil zelosContainerUtil, JsonSerializerOptions jsonOptions)
    {
        _jsonOptions = jsonOptions;
        _zelosContainerUtil = zelosContainerUtil;
        Logger = logger;

        _log = config.GetValue<bool>("Zelos:Log");
    }

    public async ValueTask<IQueryable<T>> BuildQueryable<T>(CancellationToken cancellationToken = default)
    {
        IZelosContainer container = await _zelosContainerUtil.Get(DatabaseFilePath, ContainerName, cancellationToken).NoSync();

        return container.BuildQueryable(GetJsonTypeInfo<T>());
    }

    public List<T> GetItems<T>(IQueryable<T> queryable)
    {
        if (_log && Logger.IsEnabled(LogLevel.Debug))
            _queryLog(Logger, MethodUtil.Get(), typeof(T).Name, null);

        // We're just materializing it here because the IQueryable has already been built via the container
        return queryable.ToList();
    }

    public async ValueTask<TDocument?> GetItem(string id, CancellationToken cancellationToken = default)
    {
        if (_log && Logger.IsEnabled(LogLevel.Debug))
            _readLog(Logger, MethodUtil.Get(), typeof(TDocument).Name, id, null);

        IZelosContainer container = await _zelosContainerUtil.Get(DatabaseFilePath, ContainerName, cancellationToken).NoSync();

        string? item = container.GetItem(id);

        if (item == null)
            return null;

        return JsonUtil.Deserialize(item, DocumentTypeInfo);
    }

    public async ValueTask<List<TDocument>?> GetAll(CancellationToken cancellationToken = default)
    {
        IZelosContainer container = await _zelosContainerUtil.Get(DatabaseFilePath, ContainerName, cancellationToken).NoSync();

        List<string> items = container.GetAllItems();

        if (items.Empty())
            return null;

        var list = new List<TDocument>(items.Count);
        JsonTypeInfo<TDocument> typeInfo = DocumentTypeInfo;

        for (var i = 0; i < items.Count; i++)
        {
            string item = items[i];
            var document = JsonUtil.Deserialize(item, typeInfo);

            if (document != null)
                list.Add(document);
        }

        return list;
    }

    public ValueTask<TDocument?> GetItemByIdNamePair(IdNamePair idNamePair, CancellationToken cancellationToken = default)
    {
        return GetItem(idNamePair.Id, cancellationToken);
    }

    public virtual async ValueTask<string> AddItem(TDocument document, CancellationToken cancellationToken = default)
    {
        IZelosContainer container = await _zelosContainerUtil.Get(DatabaseFilePath, ContainerName, cancellationToken).NoSync();

        string? docSerialized = JsonUtil.Serialize(document, DocumentTypeInfo);
        if (_log && Logger.IsEnabled(LogLevel.Debug))
            _writeLog(Logger, MethodUtil.Get(), typeof(TDocument).Name, docSerialized, null);

        if (docSerialized == null)
            throw new Exception("Failed to serialize document");

        _ = await container.AddItem(document.Id, docSerialized, cancellationToken).NoSync();

        return document.Id;
    }

    public virtual async ValueTask<List<TDocument>> AddItems(List<TDocument> documents, CancellationToken cancellationToken = default)
    {
        if (_log && Logger.IsEnabled(LogLevel.Debug))
        {
            _batchLog(Logger, MethodUtil.Get(), typeof(TDocument).Name, null);
        }

        IZelosContainer container = await _zelosContainerUtil.Get(DatabaseFilePath, ContainerName, cancellationToken).NoSync();

        if (documents.Count == 0)
            return documents;

        JsonTypeInfo<TDocument> typeInfo = DocumentTypeInfo;
        foreach (TDocument document in documents)
        {
            string? docSerialized = JsonUtil.Serialize(document, typeInfo);

            if (docSerialized == null)
                throw new Exception("Failed to serialize document");

            _ = await container.AddItem(document.Id, docSerialized, cancellationToken).NoSync();
        }

        return documents;
    }

    public virtual async ValueTask<string> UpdateItem(TDocument document, CancellationToken cancellationToken = default)
    {
        IZelosContainer container = await _zelosContainerUtil.Get(DatabaseFilePath, ContainerName, cancellationToken).NoSync();

        string? docSerialized = JsonUtil.Serialize(document, DocumentTypeInfo);
        if (_log && Logger.IsEnabled(LogLevel.Debug))
            _writeLog(Logger, MethodUtil.Get(), typeof(TDocument).Name, docSerialized, null);

        if (docSerialized == null)
            throw new Exception("Failed to serialize document");

        _ = await container.UpdateItem(document.Id, docSerialized, cancellationToken).NoSync();

        return document.Id;
    }

    public virtual async ValueTask<List<TDocument>> UpdateItems(List<TDocument> documents, CancellationToken cancellationToken = default)
    {
        if (_log && Logger.IsEnabled(LogLevel.Debug))
        {
            _batchLog(Logger, MethodUtil.Get(), typeof(TDocument).Name, null);
        }

        IZelosContainer container = await _zelosContainerUtil.Get(DatabaseFilePath, ContainerName, cancellationToken).NoSync();

        if (documents.Count == 0)
            return documents;

        JsonTypeInfo<TDocument> typeInfo = DocumentTypeInfo;
        for (var i = 0; i < documents.Count; i++)
        {
            TDocument document = documents[i];
            string? docSerialized = JsonUtil.Serialize(document, typeInfo);

            if (docSerialized == null)
                throw new Exception("Failed to serialize document");

            _ = await container.UpdateItem(document.Id, docSerialized, cancellationToken).NoSync();
        }

        return documents;
    }

    public virtual async ValueTask DeleteItem(string id, CancellationToken cancellationToken = default)
    {
        IZelosContainer container = await _zelosContainerUtil.Get(DatabaseFilePath, ContainerName, cancellationToken).NoSync();

        await container.DeleteItem(id, cancellationToken).NoSync();
    }

    public virtual async ValueTask DeleteAll(CancellationToken cancellationToken = default)
    {
        _deleteAllLog(Logger, MethodUtil.Get(), typeof(TDocument).Name, null);

        IZelosContainer container = await _zelosContainerUtil.Get(DatabaseFilePath, ContainerName, cancellationToken).NoSync();

        await container.DeleteAllItems(cancellationToken).NoSync();
    }
}
