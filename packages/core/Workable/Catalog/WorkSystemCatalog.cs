using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Workable;
internal sealed class WorkSystemCatalog : IWorkCatalog
{
    private readonly Lock sync = new();
    private readonly List<RegisteredWork> work = [];
    private Dictionary<WorkDefinitionId, RegisteredWork> workById = [];
    private Dictionary<string, RegisteredWork> workByName = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, IReadOnlyList<WorkDefinition>> definitionsByCategory = new Dictionary<string, IReadOnlyList<WorkDefinition>>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, IReadOnlyList<WorkDefinition>> definitionsByCategoryPath = new Dictionary<string, IReadOnlyList<WorkDefinition>>(StringComparer.OrdinalIgnoreCase);
    private readonly bool persistenceStoreAvailable;
    private readonly bool executionDiagnosticsRepositoryAvailable;
    private readonly WorkerOptions? implicitDefaultWorkerOptions;
    private readonly WorkSystemAuthorizationConfiguration authorizationConfiguration;
    private readonly ILogger authorizationLogger;
    private readonly WorkChangeStream? changes;

    public WorkSystemCatalog(
        IReadOnlyList<RegisteredWork> work,
        bool persistenceStoreAvailable,
        WorkerOptions? implicitDefaultWorkerOptions = null,
        WorkSystemAuthorizationConfiguration? authorizationConfiguration = null,
        ILogger? authorizationLogger = null,
        WorkChangeStream? changes = null,
        bool executionDiagnosticsRepositoryAvailable = false)
    {
        this.persistenceStoreAvailable = persistenceStoreAvailable;
        this.executionDiagnosticsRepositoryAvailable = executionDiagnosticsRepositoryAvailable;
        this.implicitDefaultWorkerOptions = implicitDefaultWorkerOptions;
        this.authorizationConfiguration = authorizationConfiguration ?? WorkSystemAuthorizationConfiguration.Default;
        this.authorizationLogger = authorizationLogger ?? NullLogger.Instance;
        this.changes = changes;
        foreach (var registeredWork in work)
        {
            var effectiveWork = this.PrepareWork(registeredWork);
            this.ValidateAuthorization(effectiveWork);
            this.work.Add(effectiveWork);
        }
        this.RebuildIndexes();
    }

    public bool IsFrozen { get; private set; }

    public IReadOnlyCollection<WorkDefinition> Definitions { get; private set; } = [];

    internal IReadOnlyCollection<RegisteredWork> RegisteredWork => this.work;

    public IReadOnlyList<WorkDefinition> ListByCategory(string category, bool includeSubcategories = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(category);

        var index = includeSubcategories ? this.definitionsByCategoryPath : this.definitionsByCategory;
        return index.TryGetValue(category, out var definitions) ? definitions : [];
    }

    public bool TryGet(WorkDefinitionId id, [NotNullWhen(true)] out WorkDefinition? definition)
    {
        if (this.workById.TryGetValue(id, out var registeredWork))
        {
            definition = registeredWork.Definition;
            return true;
        }

        definition = null;
        return false;
    }

    public bool TryGet(string name, [NotNullWhen(true)] out WorkDefinition? definition)
    {
        if (this.workByName.TryGetValue(name, out var registeredWork))
        {
            definition = registeredWork.Definition;
            return true;
        }

        definition = null;
        return false;
    }

    internal bool TryGetWork(WorkDefinitionId id, [NotNullWhen(true)] out RegisteredWork? registeredWork)
        => this.workById.TryGetValue(id, out registeredWork);

    internal bool TryGetWork(string name, [NotNullWhen(true)] out RegisteredWork? registeredWork)
        => this.workByName.TryGetValue(name, out registeredWork);

    internal void AddWork(RegisteredWork registeredWork)
    {
        lock (this.sync)
        {
            if (this.IsFrozen)
            {
                throw new InvalidOperationException("Work definitions cannot be added after the catalog is frozen.");
            }

            var effectiveWork = this.PrepareWork(registeredWork);
            this.ValidateAuthorization(effectiveWork);
            this.work.Add(effectiveWork);
            this.RebuildIndexes();
        }
    }

    internal void Freeze()
    {
        lock (this.sync)
        {
            this.ValidateChildExecutionRelationships();
            this.IsFrozen = true;
        }
    }

    public Task<WorkDefinitionReconfigurationOutcome> Reconfigure(
        WorkDefinitionVersion definition,
        WorkDefinitionReconfiguration changes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        cancellationToken.ThrowIfCancellationRequested();

        lock (this.sync)
        {
            if (!this.workById.TryGetValue(definition.DefinitionId, out var registeredWork))
            {
                return Task.FromResult(WorkDefinitionReconfigurationOutcome.NotFound(definition.DefinitionId.ToString()));
            }

            if (registeredWork.Definition.Revision != definition.Revision)
            {
                return Task.FromResult(WorkDefinitionReconfigurationOutcome.Conflict(registeredWork.Definition, definition.Revision));
            }

            if (changes.DefaultOptions is null && changes.Configuration is null)
            {
                return Task.FromResult(WorkDefinitionReconfigurationOutcome.Invalid(
                    registeredWork.Definition,
                    [WorkMessage.Error(
                        "workable.definition.reconfiguration.empty",
                        "Definition reconfiguration requires at least one change.",
                        "changes")]));
            }

            var updatedOptions = changes.DefaultOptions ?? registeredWork.Definition.DefaultOptions;
            var updatedConfiguration = changes.Configuration ?? registeredWork.Definition.Configuration;
            var messages = this.ValidateReconfiguration(updatedOptions, updatedConfiguration);
            if (!ChildExecutionMatches(registeredWork.Definition.Configuration, updatedConfiguration))
            {
                messages.Add(WorkMessage.Error(
                    "workable.configuration.child_execution.definition_scoped",
                    "Declared child execution relationships cannot be changed through runtime reconfiguration.",
                    "configuration.childExecution"));
            }
            if (messages.Count > 0)
            {
                return Task.FromResult(WorkDefinitionReconfigurationOutcome.Invalid(registeredWork.Definition, messages));
            }

            updatedConfiguration = updatedConfiguration with
            {
                ChildExecution = registeredWork.Definition.Configuration.ChildExecution,
            };

            var updatedDefinition = registeredWork.Definition with
            {
                DefaultOptions = updatedOptions,
                Configuration = updatedConfiguration,
                Revision = registeredWork.Definition.Revision + 1,
            };
            var index = this.work.IndexOf(registeredWork);
            if (index < 0)
            {
                return Task.FromResult(WorkDefinitionReconfigurationOutcome.NotFound(definition.DefinitionId.ToString()));
            }

            this.work[index] = registeredWork.WithDefinition(updatedDefinition);
            this.RebuildIndexes();
            this.changes?.Publish(WorkChangeKey.System().ScopeToDefinition(updatedDefinition.Name));
            this.changes?.Publish(WorkChangeKey.Definition(updatedDefinition.Name).ScopeToDefinition(updatedDefinition.Name));
            return Task.FromResult(WorkDefinitionReconfigurationOutcome.Accepted(updatedDefinition));
        }
    }

    private List<WorkMessage> ValidateReconfiguration(
        WorkerOptions options,
        WorkConfiguration configuration)
    {
        var messages = new List<WorkMessage>();
        messages.AddRange(WorkConfigurationValidator.ValidateWorkerOptions(options, "defaultOptions"));
        messages.AddRange(WorkConfigurationValidator.Validate(configuration));
        messages.AddRange(WorkConfigurationValidator.ValidatePersistenceStore(configuration, this.persistenceStoreAvailable));
        messages.AddRange(WorkConfigurationValidator.ValidateExecutionDiagnosticsRepository(configuration, this.executionDiagnosticsRepositoryAvailable));
        if (options.Configuration is { } optionConfiguration)
        {
            messages.AddRange(WorkConfigurationValidator.Validate(optionConfiguration));
            messages.AddRange(WorkConfigurationValidator.ValidatePersistenceStore(optionConfiguration, this.persistenceStoreAvailable));
            messages.AddRange(WorkConfigurationValidator.ValidateExecutionDiagnosticsRepository(optionConfiguration, this.executionDiagnosticsRepositoryAvailable));
        }

        return messages;
    }

    private void RebuildIndexes()
    {
        var duplicateIds = this.work
            .GroupBy(registeredWork => registeredWork.Definition.Id)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        if (duplicateIds.Count > 0)
        {
            throw new InvalidOperationException($"Work definition ids must be unique. Duplicate ids: {string.Join(", ", duplicateIds)}.");
        }

        var workWithNames = this.work
            .Select(registeredWork => (Work: registeredWork, registeredWork.Definition.Name))
            .ToList();

        var duplicateNames = workWithNames
            .GroupBy(registeredWork => registeredWork.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        if (duplicateNames.Count > 0)
        {
            throw new InvalidOperationException($"Work definition names must be unique within a catalog. Duplicate names: {string.Join(", ", duplicateNames)}.");
        }

        this.workById = this.work.ToDictionary(registeredWork => registeredWork.Definition.Id);
        this.workByName = workWithNames
            .ToDictionary(registeredWork => registeredWork.Name, registeredWork => registeredWork.Work, StringComparer.OrdinalIgnoreCase);
        this.Definitions = [.. this.work.Select(registeredWork => registeredWork.Definition)];
        this.definitionsByCategory = BuildCategoryIndex(this.Definitions, includeSubcategories: false);
        this.definitionsByCategoryPath = BuildCategoryIndex(this.Definitions, includeSubcategories: true);
    }

    private void ValidateChildExecutionRelationships()
    {
        var missing = this.work
            .SelectMany(parent => parent.Definition.Configuration.ChildExecution.AllowedDefinitionNames
                .Where(childName => !this.workByName.ContainsKey(childName))
                .Select(childName => $"{parent.Definition.Name} -> {childName}"))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidOperationException(
                $"Declared child work definitions must exist in the same catalog. Missing relationships: {string.Join(", ", missing)}.");
        }

        var selfReferences = this.work
            .SelectMany(parent => parent.Definition.Configuration.ChildExecution.AllowedDefinitionNames
                .Where(childName => string.Equals(parent.Definition.Name, childName, StringComparison.OrdinalIgnoreCase))
                .Select(_ => $"{parent.Definition.Name} -> {parent.Definition.Name}"))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (selfReferences.Length > 0)
        {
            throw new InvalidOperationException(
                "Declared child execution relationships cannot be self-referential. " +
                $"Invalid relationships: {string.Join(", ", selfReferences)}.");
        }

        var cycle = this.FindChildExecutionCycle();
        if (cycle is not null)
        {
            throw new InvalidOperationException(
                "Declared child execution relationships must be acyclic. " +
                $"Cycle detected: {string.Join(" -> ", cycle)}.");
        }
    }

    private IReadOnlyList<string>? FindChildExecutionCycle()
    {
        var visitStates = new Dictionary<string, ChildExecutionVisitState>(StringComparer.OrdinalIgnoreCase);
        var path = new List<string>();
        var traversal = new Stack<ChildExecutionTraversalFrame>();

        foreach (var definitionName in this.workByName.Keys.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (visitStates.ContainsKey(definitionName))
            {
                continue;
            }

            visitStates[definitionName] = ChildExecutionVisitState.Visiting;
            path.Add(definitionName);
            traversal.Push(new ChildExecutionTraversalFrame(
                definitionName,
                this.GetOrderedChildExecutionNames(definitionName),
                NextChildIndex: 0));

            while (traversal.Count > 0)
            {
                var frame = traversal.Pop();
                if (frame.NextChildIndex >= frame.ChildNames.Length)
                {
                    path.RemoveAt(path.Count - 1);
                    visitStates[frame.DefinitionName] = ChildExecutionVisitState.Visited;
                    continue;
                }

                var childName = frame.ChildNames[frame.NextChildIndex];
                traversal.Push(frame with { NextChildIndex = frame.NextChildIndex + 1 });
                if (!visitStates.TryGetValue(childName, out var childState))
                {
                    visitStates[childName] = ChildExecutionVisitState.Visiting;
                    path.Add(childName);
                    traversal.Push(new ChildExecutionTraversalFrame(
                        childName,
                        this.GetOrderedChildExecutionNames(childName),
                        NextChildIndex: 0));
                    continue;
                }

                if (childState == ChildExecutionVisitState.Visiting)
                {
                    var cycleStart = path.FindIndex(name =>
                        string.Equals(name, childName, StringComparison.OrdinalIgnoreCase));
                    return [.. path.Skip(cycleStart), childName];
                }
            }
        }

        return null;
    }

    private string[] GetOrderedChildExecutionNames(string definitionName)
        => [.. this.workByName[definitionName].Definition.Configuration.ChildExecution.AllowedDefinitionNames
            .Select(configuredChildName => this.workByName[configuredChildName].Definition.Name)
            .Order(StringComparer.OrdinalIgnoreCase)];

    private readonly record struct ChildExecutionTraversalFrame(
        string DefinitionName,
        string[] ChildNames,
        int NextChildIndex);

    private enum ChildExecutionVisitState
    {
        Visiting,
        Visited,
    }

    private static bool ChildExecutionMatches(
        WorkConfiguration current,
        WorkConfiguration updated)
        => new HashSet<string>(
            current.ChildExecution.AllowedDefinitionNames,
            StringComparer.OrdinalIgnoreCase)
            .SetEquals(updated.ChildExecution.AllowedDefinitionNames);

    private void ValidateAuthorization(RegisteredWork registeredWork)
    {
        WorkOperateAuthorizationConfigurationValidator.ValidateOrThrow(
            registeredWork.OperateAuthorization.Grants,
            registeredWork.Definition.Name);
        this.LogShadowedOperateConstraints(registeredWork);
    }

    private RegisteredWork ApplyImplicitDefaultOptions(RegisteredWork registeredWork)
    {
        if (this.implicitDefaultWorkerOptions is null || registeredWork.Definition.DefaultOptions.HasExplicitProfilingEnabled)
        {
            return registeredWork;
        }

        return registeredWork.WithDefinition(registeredWork.Definition with
        {
            DefaultOptions = registeredWork.Definition.DefaultOptions.Merge(this.implicitDefaultWorkerOptions),
        });
    }

    private RegisteredWork PrepareWork(RegisteredWork registeredWork)
    {
        var effectiveWork = SnapshotChildExecution(this.ApplyImplicitDefaultOptions(registeredWork));
        var snapshot = effectiveWork.Definition.SnapshotMetadata();
        return ReferenceEquals(snapshot, effectiveWork.Definition)
            ? effectiveWork
            : effectiveWork.WithDefinition(snapshot);
    }

    private static RegisteredWork SnapshotChildExecution(RegisteredWork registeredWork)
    {
        var childExecution = registeredWork.Definition.Configuration.ChildExecution.Snapshot();
        if (ReferenceEquals(childExecution, registeredWork.Definition.Configuration.ChildExecution))
        {
            return registeredWork;
        }

        return registeredWork.WithDefinition(registeredWork.Definition with
        {
            Configuration = registeredWork.Definition.Configuration with
            {
                ChildExecution = childExecution,
            },
        });
    }

    private void LogShadowedOperateConstraints(RegisteredWork registeredWork)
    {
        var shadowedGroups = registeredWork.OperateAuthorization.Grants
            .Where(grant => grant.HasConstraints && grant.Groups.Count > 0 &&
                (grant.Permissions & WorkOperationPermissions.Operate) != 0)
            .SelectMany(grant => grant.Groups)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(group => new
            {
                Group = group,
                ShadowedByOperateAll = this.authorizationConfiguration.OperateAllWorkGroups.Contains(group),
                ShadowedByWorkAdministrators = this.authorizationConfiguration.WorkAdministratorGroups.Contains(group),
            })
            .Where(entry => entry.ShadowedByOperateAll || entry.ShadowedByWorkAdministrators)
            .ToList();
        if (shadowedGroups.Count == 0)
        {
            return;
        }

        var descriptions = shadowedGroups.Select(entry =>
        {
            var grants = new List<string>(2);
            if (entry.ShadowedByOperateAll)
            {
                grants.Add("AllowOperateAllWorkToGroups(...)");
            }

            if (entry.ShadowedByWorkAdministrators)
            {
                grants.Add("WorkAdministrators(...)");
            }

            return $"{entry.Group} ({string.Join(", ", grants)})";
        });
        this.authorizationLogger.LogWarning(
            "Work '{WorkName}' configures constrained operate requirements for groups that already receive unconditional system-level operate access: {ShadowedGroups}. Ordinary operations bypass those constraints. Approval, rejection and resolution still require matching grants and constraints.",
            registeredWork.Definition.Name,
            string.Join(", ", descriptions));
    }

    private static Dictionary<string, IReadOnlyList<WorkDefinition>> BuildCategoryIndex(
        IEnumerable<WorkDefinition> definitions,
        bool includeSubcategories)
    {
        var groups = new Dictionary<string, List<WorkDefinition>>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in definitions)
        {
            var categories = includeSubcategories
                ? GetCategoryPath(definition.Category)
                : [definition.Category];

            foreach (var category in categories)
            {
                if (!groups.TryGetValue(category, out var categoryDefinitions))
                {
                    categoryDefinitions = [];
                    groups[category] = categoryDefinitions;
                }

                categoryDefinitions.Add(definition);
            }
        }

        return groups.ToDictionary(
            group => group.Key,
            group => (IReadOnlyList<WorkDefinition>)[.. group.Value
                .OrderBy(definition => definition.Category, StringComparer.OrdinalIgnoreCase)
                .ThenBy(definition => definition.Name, StringComparer.OrdinalIgnoreCase)],
            StringComparer.OrdinalIgnoreCase);
    }

    private static List<string> GetCategoryPath(string category)
    {
        var path = new List<string>();
        var parts = category
            .Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 1; i <= parts.Length; i++)
        {
            path.Add(string.Join(':', parts.Take(i)));
        }

        return path.Count == 0 ? [WorkDefinitionMetadataDefaults.Category] : path;
    }
}
