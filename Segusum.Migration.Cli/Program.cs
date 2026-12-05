using Segusum.Scripting.Tooling;
using Segusum.Scripting.Core;

if (args.Length == 0 || args[0] is "--help" or "-h")
{
    Console.WriteLine("segusum migrate-csharp <file.cs> --world WORLD [--output FILE] [--audit] [--emit-partial] [--method NAME] [--context-root DIR] [--dry-run]");
    Console.WriteLine("segusum audit-ownership <file.seg> --runtime-root DIR --history FILE [--apply]");
    Console.WriteLine("segusum migrate-world-state <file.cs> --world WORLD --output FILE.seg --remaining-csharp FILE.cs [--class NAME] [--context-root DIR]");
    Console.WriteLine("segusum migrate-rooms <file.cs> --world WORLD --output NEW.seg [--class NAME]");
    Console.WriteLine("segusum migrate-objectives <file.cs> --world WORLD --output NEW.seg [--class NAME]");
    Console.WriteLine("segusum migrate-objects <file.cs> --world WORLD --output NEW_DIR --remaining-csharp NEW.cs [--class NAME]");
    Console.WriteLine("segusum migrate-visuals <file.cs> --world WORLD --output NEW_DIR --remaining-csharp NEW.cs [--class NAME]");
    Console.WriteLine("segusum migrate-named-cutscene-ids <file.cs> --world WORLD --output NEW_DIR --remaining-csharp NEW.cs [--class NAME]");
    Console.WriteLine("segusum migrate-text-entities <file.cs> --world WORLD --output NEW_DIR --remaining-csharp NEW.cs [--class NAME]");
    Console.WriteLine("segusum migrate-room-aspects <file.cs> <rooms.seg> --output NEW.seg");
    Console.WriteLine("segusum migrate-room-behaviors <rooms.seg> <handlers.seg> <names.cs> <cycles.cs> --output NEW_DIR");
    Console.WriteLine("segusum migrate-object-names <names.cs> <objects.seg>... --output NEW_DIR");
    Console.WriteLine("segusum migrate-explanation-visibility <visibility.cs> <explanations.seg> <text-inputs.seg> --output NEW_DIR");
    Console.WriteLine("segusum migrate-exp-links <links.cs> <entities.seg>... --output NEW_DIR");
    Console.WriteLine("segusum migrate-private-helpers <functions.seg> <helpers.cs>... --output NEW_DIR");
    Console.WriteLine("segusum migrate-invariants <file.cs> --world WORLD --output NEW.seg");
    Console.WriteLine("segusum parse-seg <file.seg>");
    Console.WriteLine("segusum audit-seg-declarations <generated.seg> --runtime-root DIR [--exclude FILE]...");
    Console.WriteLine("segusum extract-new-seg-declarations <generated.seg> --runtime-root DIR --output FILE [--exclude FILE]...");
    Console.WriteLine("segusum merge-seg <base.seg> <addition.seg>... --output FILE");
    return 0;
}
if (string.Equals(args[0], "migrate-world-state", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length < 2) { Console.Error.WriteLine("Missing C# input."); return 2; }
    var sourcePath = Path.GetFullPath(args[1]);
    string? worldId = null, segOutput = null, residualOutput = null, context = null;
    var className = "World";
    for (var i = 2; i < args.Length; i++)
    {
        if (i + 1 == args.Length) { Console.Error.WriteLine("Missing option value: " + args[i]); return 2; }
        var option = args[i]; var value = args[++i];
        switch (option)
        {
            case "--world": worldId = value; break;
            case "--class": className = value; break;
            case "--output": segOutput = Path.GetFullPath(value); break;
            case "--remaining-csharp": residualOutput = Path.GetFullPath(value); break;
            case "--context-root": context = Path.GetFullPath(value); break;
            default: Console.Error.WriteLine("Unknown option: " + option); return 2;
        }
    }
    if (string.IsNullOrWhiteSpace(worldId) || segOutput == null || residualOutput == null ||
        new[] { sourcePath, segOutput, residualOutput }.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 3 ||
        File.Exists(segOutput) || File.Exists(residualOutput))
    {
        Console.Error.WriteLine("Specify --world and two distinct, new preview output paths. The original C# is never overwritten.");
        return 2;
    }
    var migration = CSharpToSegTranspiler.MigrateWorldState(sourcePath, File.ReadAllText(sourcePath), worldId, className, context);
    foreach (var diagnostic in migration.Diagnostics) Console.Error.WriteLine(diagnostic.Reason);
    if (!migration.Succeeded) return 1;
    File.WriteAllText(segOutput, migration.SegText);
    File.WriteAllText(residualOutput, migration.RemainingCSharp);
    Console.WriteLine($"Migrated {migration.Fields.Count} fields; start-state={migration.StartStateMigrated}. Review previews before replacing source.");
    return 0;
}
if (string.Equals(args[0], "migrate-rooms", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length < 2) { Console.Error.WriteLine("Missing C# input."); return 2; }
    var source = Path.GetFullPath(args[1]);
    string? worldId = null, roomsOutput = null;
    var className = "World";
    for (var i = 2; i < args.Length; i++)
    {
        if (i + 1 == args.Length) { Console.Error.WriteLine("Missing option value: " + args[i]); return 2; }
        var option = args[i]; var value = args[++i];
        switch (option)
        {
            case "--world": worldId = value; break;
            case "--class": className = value; break;
            case "--output": roomsOutput = Path.GetFullPath(value); break;
            default: Console.Error.WriteLine("Unknown option: " + option); return 2;
        }
    }
    if (string.IsNullOrWhiteSpace(worldId) || roomsOutput == null || File.Exists(roomsOutput) ||
        string.Equals(source, roomsOutput, StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine("Specify --world and a new preview output path. The original C# is never overwritten.");
        return 2;
    }
    var roomsResult = RoomDeclarationMigration.Migrate(source, File.ReadAllText(source), worldId, className);
    foreach (var diagnostic in roomsResult.Diagnostics) Console.Error.WriteLine(diagnostic.Reason);
    if (!roomsResult.Succeeded) return 1;
    File.WriteAllText(roomsOutput, roomsResult.SegText);
    Console.WriteLine($"Migrated {roomsResult.Rooms.Count} room declarations. Review preview before replacing source.");
    return 0;
}
if (string.Equals(args[0], "migrate-objectives", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length < 2) { Console.Error.WriteLine("Missing C# input."); return 2; }
    var source = Path.GetFullPath(args[1]);
    string? worldId = null, objectivesOutput = null;
    var className = "World";
    for (var i = 2; i < args.Length; i++)
    {
        if (i + 1 == args.Length) { Console.Error.WriteLine("Missing option value: " + args[i]); return 2; }
        var option = args[i]; var value = args[++i];
        switch (option)
        {
            case "--world": worldId = value; break;
            case "--class": className = value; break;
            case "--output": objectivesOutput = Path.GetFullPath(value); break;
            default: Console.Error.WriteLine("Unknown option: " + option); return 2;
        }
    }
    if (string.IsNullOrWhiteSpace(worldId) || objectivesOutput == null || File.Exists(objectivesOutput) ||
        string.Equals(source, objectivesOutput, StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine("Specify --world and a new preview output path. The original C# is never overwritten.");
        return 2;
    }
    var objectivesResult = ObjectiveDeclarationMigration.Migrate(source, File.ReadAllText(source), worldId, className);
    foreach (var diagnostic in objectivesResult.Diagnostics) Console.Error.WriteLine(diagnostic.Reason);
    if (!objectivesResult.Succeeded) return 1;
    File.WriteAllText(objectivesOutput, objectivesResult.SegText);
    Console.WriteLine($"Migrated {objectivesResult.Objectives.Count} objective declarations. Review preview before replacing source.");
    return 0;
}
if (string.Equals(args[0], "migrate-objects", StringComparison.OrdinalIgnoreCase) ||
    string.Equals(args[0], "migrate-visuals", StringComparison.OrdinalIgnoreCase) ||
    string.Equals(args[0], "migrate-text-entities", StringComparison.OrdinalIgnoreCase) ||
    string.Equals(args[0], "migrate-named-cutscene-ids", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length < 2) { Console.Error.WriteLine("Missing C# input."); return 2; }
    var inputPath = Path.GetFullPath(args[1]);
    string? objectWorld = null, objectOutput = null, objectRemaining = null;
    var objectClass = "World";
    for (var i = 2; i < args.Length; i++)
    {
        if (i + 1 == args.Length) { Console.Error.WriteLine("Missing option value: " + args[i]); return 2; }
        var option = args[i]; var value = args[++i];
        switch (option)
        {
            case "--world": objectWorld = value; break;
            case "--class": objectClass = value; break;
            case "--output": objectOutput = Path.GetFullPath(value); break;
            case "--remaining-csharp": objectRemaining = Path.GetFullPath(value); break;
            default: Console.Error.WriteLine("Unknown option: " + option); return 2;
        }
    }
    if (string.IsNullOrWhiteSpace(objectWorld) || objectOutput == null || objectRemaining == null ||
        Directory.Exists(objectOutput) || File.Exists(objectOutput) || File.Exists(objectRemaining) ||
        string.Equals(inputPath, objectRemaining, StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine("Specify --world, a new output directory and a new remaining C# path."); return 2;
    }
    if (string.Equals(args[0], "migrate-named-cutscene-ids", StringComparison.OrdinalIgnoreCase))
    {
        var scenes = ObjectDeclarationMigration.MigrateNamedCutsceneIds(inputPath, File.ReadAllText(inputPath), objectWorld, objectClass);
        foreach (var diagnostic in scenes.Diagnostics) Console.Error.WriteLine(diagnostic.Reason);
        if (!scenes.Succeeded) return 1;
        Directory.CreateDirectory(objectOutput);
        foreach (var file in scenes.SegFiles) File.WriteAllText(Path.Combine(objectOutput, file.Key), file.Value);
        File.WriteAllText(objectRemaining, scenes.RemainingCSharp);
        Console.WriteLine($"Migrated {scenes.Count} named cutscene IDs; AST round-trip OK. Preview only.");
        return 0;
    }
    if (string.Equals(args[0], "migrate-text-entities", StringComparison.OrdinalIgnoreCase))
    {
        var textEntities = ObjectDeclarationMigration.MigrateTextEntities(inputPath, File.ReadAllText(inputPath), objectWorld, objectClass);
        foreach (var diagnostic in textEntities.Diagnostics) Console.Error.WriteLine(diagnostic.Reason);
        if (!textEntities.Succeeded) return 1;
        Directory.CreateDirectory(objectOutput);
        foreach (var file in textEntities.SegFiles) File.WriteAllText(Path.Combine(objectOutput, file.Key), file.Value);
        File.WriteAllText(objectRemaining, textEntities.RemainingCSharp);
        Console.WriteLine($"Migrated {textEntities.ExplanationCount} explanations and {textEntities.TextInputCount} text inputs.");
        return 0;
    }
    if (string.Equals(args[0], "migrate-visuals", StringComparison.OrdinalIgnoreCase))
    {
        var visuals = ObjectDeclarationMigration.MigrateVisuals(inputPath, File.ReadAllText(inputPath), objectWorld, objectClass);
        foreach (var diagnostic in visuals.Diagnostics) Console.Error.WriteLine(diagnostic.Reason);
        if (!visuals.Succeeded) return 1;
        Directory.CreateDirectory(objectOutput);
        foreach (var file in visuals.SegFiles) File.WriteAllText(Path.Combine(objectOutput, file.Key), file.Value);
        File.WriteAllText(objectRemaining, visuals.RemainingCSharp);
        Console.WriteLine($"Migrated {visuals.AspectCount} aspects and {visuals.AlternatePositionCount} alternate positions.");
        return 0;
    }
    var objects = ObjectDeclarationMigration.Migrate(inputPath, File.ReadAllText(inputPath), objectWorld, objectClass);
    foreach (var diagnostic in objects.Diagnostics) Console.Error.WriteLine(diagnostic.Reason);
    if (!objects.Succeeded) return 1;
    Directory.CreateDirectory(objectOutput);
    foreach (var file in objects.SegFiles) File.WriteAllText(Path.Combine(objectOutput, file.Key), file.Value);
    File.WriteAllText(objectRemaining, objects.RemainingCSharp);
    Console.WriteLine($"Migrated {objects.ObjectCount} objects and {objects.CharacterCount} characters.");
    return 0;
}
if (string.Equals(args[0], "migrate-room-aspects", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 5 || args[3] != "--output")
    { Console.Error.WriteLine("Usage: migrate-room-aspects <file.cs> <rooms.seg> --output NEW.seg"); return 2; }
    var aspectSource = Path.GetFullPath(args[1]);
    var aspectRooms = Path.GetFullPath(args[2]);
    var aspectOutput = Path.GetFullPath(args[4]);
    if (File.Exists(aspectOutput) || new[] { aspectSource, aspectRooms, aspectOutput }.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 3)
    { Console.Error.WriteLine("Specify a new output file; neither input is overwritten."); return 2; }
    var aspectResult = CSharpToSegTranspiler.MigrateRoomAspects(aspectSource, File.ReadAllText(aspectSource),
        new DslSource(aspectRooms, File.ReadAllText(aspectRooms)));
    foreach (var diagnostic in aspectResult.Diagnostics) Console.Error.WriteLine(diagnostic.Reason);
    if (!aspectResult.Succeeded) return 1;
    File.WriteAllText(aspectOutput, aspectResult.SegText);
    Console.WriteLine($"Migrated {aspectResult.Rooms.Count} room aspect blocks; comments={aspectResult.Comments}; round-trip OK. Preview only.");
    return 0;
}
if (string.Equals(args[0], "migrate-private-helpers", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length < 5 || args[args.Length - 2] != "--output")
    { Console.Error.WriteLine("Usage: migrate-private-helpers <functions.seg> <helpers.cs>... --output NEW_DIR"); return 2; }
    var inputs = args.Skip(1).Take(args.Length - 3).Select(Path.GetFullPath).ToArray();
    var directory = Path.GetFullPath(args[args.Length - 1]);
    if (Directory.Exists(directory) || File.Exists(directory) ||
        inputs.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != inputs.Length)
    { Console.Error.WriteLine("Use distinct filenames and a new preview directory."); return 2; }
    var sources = inputs.Select(p => new DslSource(p, File.ReadAllText(p))).ToArray();
    var migration = CSharpToSegTranspiler.MigratePrivateHelpers(sources[0], sources.Skip(1).ToArray());
    foreach (var diagnostic in migration.Diagnostics) Console.Error.WriteLine(diagnostic.Reason);
    if (!migration.Succeeded) return 1;
    Directory.CreateDirectory(directory);
    File.WriteAllText(Path.Combine(directory, Path.GetFileName(inputs[0])), migration.SegText);
    foreach (var file in migration.RemainingCSharp) File.WriteAllText(Path.Combine(directory, file.Key), file.Value);
    foreach (var name in migration.Migrated) Console.WriteLine("MIGRATED " + name);
    foreach (var reason in migration.Retained) Console.WriteLine("RETAINED " + reason);
    Console.WriteLine($"Private helpers: migrated={migration.Migrated.Count}; retained={migration.Retained.Count}; AST round-trip OK. Preview only.");
    return 0;
}
if (string.Equals(args[0], "migrate-exp-links", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length < 5 || args[args.Length - 2] != "--output")
    { Console.Error.WriteLine("Usage: migrate-exp-links <links.cs> <entities.seg>... --output NEW_DIR"); return 2; }
    var inputs = args.Skip(1).Take(args.Length - 3).Select(Path.GetFullPath).ToArray();
    var directory = Path.GetFullPath(args[args.Length - 1]);
    if (Directory.Exists(directory) || File.Exists(directory) ||
        inputs.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != inputs.Length ||
        inputs.Any(p => string.Equals(Path.GetFileName(p), "ExplanationGroups.seg", StringComparison.OrdinalIgnoreCase)))
    { Console.Error.WriteLine("Use distinct filenames, no preexisting groups file and a new preview directory."); return 2; }
    var sources = inputs.Select(p => new DslSource(p, File.ReadAllText(p))).ToArray();
    var migration = CSharpToSegTranspiler.MigrateExplanationLinks(sources[0], sources.Skip(1).ToArray());
    foreach (var diagnostic in migration.Diagnostics) Console.Error.WriteLine(diagnostic.Reason);
    if (!migration.Succeeded) return 1;
    Directory.CreateDirectory(directory);
    foreach (var file in migration.SegFiles) File.WriteAllText(Path.Combine(directory, file.Key), file.Value);
    File.WriteAllText(Path.Combine(directory, Path.GetFileName(inputs[0])), migration.RemainingCSharp);
    Console.WriteLine($"Explanation links: groups={migration.Groups}; families={migration.Families}; contexts={migration.Contexts}; custom={migration.CustomGroups}; object exclusions={migration.ObjectExclusions}; objective exclusions={migration.ObjectiveExclusions}; continuations={migration.Continuations}; correct={migration.CorrectExplanations}; general={migration.GeneralExclusions}; text-input defaults={migration.TextInputDefaults}; AST round-trip OK. Preview only.");
    return 0;
}
if (string.Equals(args[0], "migrate-explanation-visibility", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 6 || args[4] != "--output")
    { Console.Error.WriteLine("Usage: migrate-explanation-visibility <visibility.cs> <explanations.seg> <text-inputs.seg> --output NEW_DIR"); return 2; }
    var inputs = args.Skip(1).Take(3).Select(Path.GetFullPath).ToArray();
    var directory = Path.GetFullPath(args[5]);
    if (Directory.Exists(directory) || File.Exists(directory) ||
        inputs.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != inputs.Length)
    { Console.Error.WriteLine("Use distinct filenames and a new preview directory."); return 2; }
    var sources = inputs.Select(p => new DslSource(p, File.ReadAllText(p))).ToArray();
    var migration = CSharpToSegTranspiler.MigrateExplanationVisibility(sources[0], sources.Skip(1).ToArray());
    foreach (var diagnostic in migration.Diagnostics) Console.Error.WriteLine(diagnostic.Reason);
    if (!migration.Succeeded) return 1;
    Directory.CreateDirectory(directory);
    foreach (var file in migration.SegFiles) File.WriteAllText(Path.Combine(directory, file.Key), file.Value);
    File.WriteAllText(Path.Combine(directory, Path.GetFileName(inputs[0])), migration.RemainingCSharp);
    Console.WriteLine($"Explanation visibility: targets={migration.VisibleCount}; text-inputs={migration.FilterCount}; exclusions={migration.ExclusionCount}; AST round-trip OK. Preview only.");
    return 0;
}
if (string.Equals(args[0], "migrate-object-names", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length < 5 || args[args.Length - 2] != "--output")
    { Console.Error.WriteLine("Usage: migrate-object-names <names.cs> <objects.seg>... --output NEW_DIR"); return 2; }
    var inputs = args.Skip(1).Take(args.Length - 3).Select(Path.GetFullPath).ToArray();
    var directory = Path.GetFullPath(args[args.Length - 1]);
    if (Directory.Exists(directory) || File.Exists(directory) ||
        inputs.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != inputs.Length)
    { Console.Error.WriteLine("Use distinct input filenames and a new preview directory."); return 2; }
    var sources = inputs.Select(p => new DslSource(p, File.ReadAllText(p))).ToArray();
    var migration = CSharpToSegTranspiler.MigrateObjectNames(sources[0], sources.Skip(1).ToArray());
    foreach (var diagnostic in migration.Diagnostics) Console.Error.WriteLine(diagnostic.Reason);
    if (!migration.Succeeded) return 1;
    Directory.CreateDirectory(directory);
    foreach (var file in migration.SegFiles) File.WriteAllText(Path.Combine(directory, file.Key), file.Value);
    File.WriteAllText(Path.Combine(directory, Path.GetFileName(inputs[0])), migration.RemainingCSharp);
    Console.WriteLine($"Dynamic object names: branches={migration.Branches}; targets={migration.Names}; AST round-trip OK. Preview only.");
    return 0;
}
if (string.Equals(args[0], "migrate-room-behaviors", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 7 || args[5] != "--output")
    { Console.Error.WriteLine("Usage: migrate-room-behaviors <rooms.seg> <handlers.seg> <names.cs> <cycles.cs> --output NEW_DIR"); return 2; }
    var inputs = args.Skip(1).Take(4).Select(Path.GetFullPath).ToArray();
    var directory = Path.GetFullPath(args[6]);
    if (Directory.Exists(directory) || File.Exists(directory) || inputs.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 4)
    { Console.Error.WriteLine("Use four distinct inputs and a new preview directory."); return 2; }
    var sources = inputs.Select(p => new DslSource(p, File.ReadAllText(p))).ToArray();
    var migration = CSharpToSegTranspiler.MigrateRoomBehaviors(sources[0], sources[1], sources[2], sources[3]);
    foreach (var diagnostic in migration.Diagnostics) Console.Error.WriteLine(diagnostic.Reason);
    if (!migration.Succeeded) return 1;
    Directory.CreateDirectory(directory);
    for (var i = 0; i < migration.SegFiles.Count; i++)
        File.WriteAllText(Path.Combine(directory, "Rooms" + (i + 1) + ".seg"), migration.SegFiles[i]);
    File.WriteAllText(Path.Combine(directory, "names.cs"), migration.RemainingNamesCSharp);
    File.WriteAllText(Path.Combine(directory, "cycles.cs"), migration.RemainingCyclesCSharp);
    Console.WriteLine($"Rooms={migration.Rooms}; dynamic-name={migration.Names}; room-cycle={migration.Cycles}; room-changed={migration.Handlers}; helpers={migration.Helpers}; AST round-trip OK. Preview only.");
    return 0;
}
if (string.Equals(args[0], "migrate-invariants", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 6 || args[2] != "--world" || args[4] != "--output")
    { Console.Error.WriteLine("Usage: migrate-invariants <file.cs> --world WORLD --output NEW.seg"); return 2; }
    var source = Path.GetFullPath(args[1]);
    var invariantOutput = Path.GetFullPath(args[5]);
    if (File.Exists(invariantOutput) || string.Equals(source, invariantOutput, StringComparison.OrdinalIgnoreCase))
    { Console.Error.WriteLine("Specify a new output file."); return 2; }
    var migration = CSharpToSegTranspiler.MigrateInvariantConditions(source, File.ReadAllText(source), args[3]);
    foreach (var diagnostic in migration.Diagnostics) Console.Error.WriteLine(diagnostic.Reason);
    if (!migration.Succeeded) return 1;
    File.WriteAllText(invariantOutput, migration.SegText);
    Console.WriteLine($"Invariant conditions: statements={migration.Statements}; helpers={migration.Helpers}; comments={migration.Comments}; structural round-trip OK. Preview only.");
    return 0;
}
if (string.Equals(args[0], "parse-seg", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 2) { Console.Error.WriteLine("Usage: parse-seg <file.seg>"); return 2; }
    var segPath = Path.GetFullPath(args[1]);
    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
    var parsed = DslParser.Parse(new Segusum.Scripting.Core.DslSource(segPath, File.ReadAllText(segPath)));
    stopwatch.Stop();
    Console.WriteLine($"file: {segPath}");
    Console.WriteLine($"declarations: {parsed.Document.Declarations.Count}");
    Console.WriteLine($"diagnostics: {parsed.Diagnostics.Count}");
    Console.WriteLine($"elapsed-ms: {stopwatch.Elapsed.TotalMilliseconds:0}");
    Console.WriteLine($"managed-memory: {GC.GetTotalMemory(false)}");
    foreach (var diagnostic in parsed.Diagnostics) Console.WriteLine($"{diagnostic.Id}: {diagnostic.Span.Line}:{diagnostic.Span.Column}: {diagnostic.Message}");
    return parsed.Diagnostics.Count == 0 ? 0 : 1;
}
if (string.Equals(args[0], "audit-seg-declarations", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length < 2) { Console.Error.WriteLine("Usage: audit-seg-declarations <generated.seg> --runtime-root DIR [--exclude FILE]..."); return 2; }
    var generatedPath = Path.GetFullPath(args[1]); string? runtimeRoot = null; var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 2; i < args.Length; i++)
    {
        if (args[i] == "--runtime-root") runtimeRoot = Path.GetFullPath(args[++i]);
        else if (args[i] == "--exclude") excluded.Add(Path.GetFullPath(args[++i]));
        else { Console.Error.WriteLine($"Unknown option: {args[i]}"); return 2; }
    }
    if (runtimeRoot == null) { Console.Error.WriteLine("--runtime-root is required."); return 2; }
    var runtimeFiles = Directory.EnumerateFiles(runtimeRoot, "*.seg", SearchOption.AllDirectories)
        .Where(x => !excluded.Contains(Path.GetFullPath(x))
            && !x.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !x.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
        .Select(x => (x, File.ReadAllText(x)));
    var auditResult = SegDocumentMerger.Audit(generatedPath, File.ReadAllText(generatedPath), runtimeFiles);
    foreach (var entry in auditResult.Entries) Console.WriteLine($"{entry.Status}: {entry.Identity} body-sha256={entry.GeneratedBodyHash} existing={entry.ExistingPath ?? "-"}");
    Console.WriteLine($"Generated declarations: {auditResult.Entries.Count}");
    Console.WriteLine($"Already present identical: {auditResult.Entries.Count(x => x.Status == "AlreadyPresent")}");
    Console.WriteLine($"New declarations to integrate: {auditResult.Entries.Count(x => x.Status == "New")}");
    Console.WriteLine($"Conflicts: {auditResult.Entries.Count(x => x.Status == "Conflict")}");
    foreach (var diagnostic in auditResult.Diagnostics) Console.Error.WriteLine(diagnostic);
    return auditResult.Succeeded ? 0 : 1;
}
if (string.Equals(args[0], "extract-new-seg-declarations", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length < 2) { Console.Error.WriteLine("Usage: extract-new-seg-declarations <generated.seg> --runtime-root DIR --output FILE [--exclude FILE]..."); return 2; }
    var generatedPath = Path.GetFullPath(args[1]); string? runtimeRoot = null; string? extractOutput = null; var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 2; i < args.Length; i++)
    {
        if (args[i] == "--runtime-root") runtimeRoot = Path.GetFullPath(args[++i]);
        else if (args[i] == "--output") extractOutput = Path.GetFullPath(args[++i]);
        else if (args[i] == "--exclude") excluded.Add(Path.GetFullPath(args[++i]));
        else { Console.Error.WriteLine($"Unknown option: {args[i]}"); return 2; }
    }
    if (runtimeRoot == null || extractOutput == null) { Console.Error.WriteLine("--runtime-root and --output are required."); return 2; }
    var runtimeFiles = Directory.EnumerateFiles(runtimeRoot, "*.seg", SearchOption.AllDirectories)
        .Where(x => !excluded.Contains(Path.GetFullPath(x))
            && !x.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !x.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
        .Select(x => (x, File.ReadAllText(x)));
    var extracted = SegDocumentMerger.ExtractNewDeclarations(generatedPath, File.ReadAllText(generatedPath), runtimeFiles);
    foreach (var diagnostic in extracted.Audit.Diagnostics) Console.Error.WriteLine(diagnostic);
    if (!extracted.Audit.Succeeded) return 1;
    Directory.CreateDirectory(Path.GetDirectoryName(extractOutput)!);
    File.WriteAllText(extractOutput, extracted.NewOnlyText);
    Console.WriteLine($"new-only: {extractOutput}");
    Console.WriteLine($"new-declarations: {extracted.Audit.Entries.Count(x => x.Status == "New")}");
    return 0;
}
if (string.Equals(args[0], "merge-seg", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length < 4) { Console.Error.WriteLine("Usage: merge-seg <base.seg> <addition.seg>... --output FILE"); return 2; }
    var basePath = Path.GetFullPath(args[1]); string? mergeOutput = null; var additions = new List<(string Path, string Text)>();
    for (var i = 2; i < args.Length; i++)
    {
        if (args[i] == "--output") { mergeOutput = Path.GetFullPath(args[++i]); continue; }
        var path = Path.GetFullPath(args[i]); additions.Add((path, File.ReadAllText(path)));
    }
    if (mergeOutput == null || additions.Count == 0) { Console.Error.WriteLine("Usage: merge-seg <base.seg> <addition.seg>... --output FILE"); return 2; }
    var merged = SegDocumentMerger.Merge(basePath, File.ReadAllText(basePath), additions);
    foreach (var diagnostic in merged.Diagnostics) Console.Error.WriteLine(diagnostic);
    if (!merged.Succeeded) return 1;
    Directory.CreateDirectory(Path.GetDirectoryName(mergeOutput)!);
    File.WriteAllText(mergeOutput, merged.Text);
    Console.WriteLine($"merged: {mergeOutput}");
    return 0;
}
if (string.Equals(args[0], "audit-ownership", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length < 2) { Console.Error.WriteLine("Usage: audit-ownership <file.seg> --runtime-root DIR --history FILE [--apply] [--methods-only]"); return 2; }
    var segPath = Path.GetFullPath(args[1]); string? runtimeRoot = null; string? history = null; var apply = false; var methodsOnly = false;
    for (var i = 2; i < args.Length; i++)
        switch (args[i])
        {
            case "--runtime-root": runtimeRoot = Path.GetFullPath(args[++i]); break;
            case "--history": history = Path.GetFullPath(args[++i]); break;
            case "--apply": apply = true; break;
            case "--methods-only": methodsOnly = true; break;
            default: Console.Error.WriteLine($"Unknown option: {args[i]}"); return 2;
        }
    if (runtimeRoot == null || history == null) { Console.Error.WriteLine("Both --runtime-root and --history are required."); return 2; }
    var runtimeFiles = Directory.EnumerateFiles(runtimeRoot, "*.cs", SearchOption.AllDirectories)
        .Where(x => !x.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !x.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !x.Contains(Path.DirectorySeparatorChar + "docs" + Path.DirectorySeparatorChar + "migration-inputs" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    var report = SegOwnership.Analyze(segPath, runtimeFiles, history);
    Console.WriteLine("OWNED BY SEG -> REMOVE FROM C#:"); foreach (var x in report.RemoveFromCSharp) Console.WriteLine("  " + x);
    Console.WriteLine("REFERENCED BY SEG BUT OWNED BY C# -> KEEP:"); foreach (var x in report.KeepInCSharp) Console.WriteLine("  " + x);
    Console.WriteLine("REFERENCE-ONLY SYMBOLS MISSING FROM ACTIVE C#:"); foreach (var x in report.MissingReferenceOnlyRuntimeSymbols) Console.WriteLine("  " + x);
    Console.WriteLine("C# SYMBOLS NOT USED BY THIS SEG:"); foreach (var x in report.CSharpSymbolsNotUsedBySeg) Console.WriteLine("  " + x);
    Console.WriteLine("SEG OWNED SYMBOL WITHOUT MATCHING LEGACY C#:"); foreach (var x in report.SegOwnedWithoutMatchingLegacy) Console.WriteLine("  " + x);
    Console.WriteLine("SEG-OWNED SAFE TO REMOVE:"); foreach (var x in report.MethodsToRemove) Console.WriteLine("  " + x.Name + "(" + string.Join(", ", x.ParameterTypes) + "): " + x.ReturnType + " [" + x.Path + "]");
    Console.WriteLine("SEG-DEFINED BUT REFERENCED BY ACTIVE C#:"); foreach (var x in report.MethodsReferencedByActiveCSharp) Console.WriteLine("  " + x.Name + "(" + string.Join(", ", x.ParameterTypes) + "): " + x.ReturnType + " [" + x.Path + "]");
    Console.WriteLine("C#-OWNED / REFERENCE-ONLY:"); foreach (var x in report.MethodsKept.Where(x => report.SegMethods.All(s => !string.Equals(s.Name, x.Name, StringComparison.Ordinal)))) Console.WriteLine("  " + x.Name + "(" + string.Join(", ", x.ParameterTypes) + "): " + x.ReturnType);
    Console.WriteLine("AMBIGUOUS METHOD MATCHES:"); foreach (var x in report.AmbiguousMethodMatches) Console.WriteLine("  " + x.Name + "(" + string.Join(", ", x.ParameterTypes) + "): " + x.ReturnType + " [" + x.Path + "]");
    Console.WriteLine("SEG METHODS WITHOUT LEGACY MATCH:"); foreach (var x in report.SegMethodsWithoutMatchingLegacy) Console.WriteLine("  " + x);
    if (report.Ambiguities.Count != 0) { Console.WriteLine("AMBIGUITIES:"); foreach (var x in report.Ambiguities) Console.WriteLine("  " + x); return 3; }
    if (apply)
    {
        foreach (var file in SegOwnership.ApplyRemoval(report, includeRuntimeIds: !methodsOnly)) Console.WriteLine("UPDATED: " + file);
        Console.WriteLine("HISTORICAL SOURCE: " + history);
    }
    return 0;
}
if (!string.Equals(args[0], "migrate-csharp", StringComparison.OrdinalIgnoreCase) || args.Length < 2)
{
    Console.Error.WriteLine("Usage: migrate-csharp <file.cs> --world WORLD [--output FILE] [--audit] [--emit-partial] [--method NAME] [--context-root DIR] [--dry-run]");
    return 2;
}
var input = Path.GetFullPath(args[1]); var output = (string?)null; var partial = false; var audit = false; var dryRun = false; string? method = null; string? world = null; string? contextRoot = null;
for (var i = 2; i < args.Length; i++)
    switch (args[i])
    {
        case "--output": output = Path.GetFullPath(args[++i]); break;
        case "--emit-partial": partial = true; break;
        case "--audit": audit = true; break;
        case "--dry-run": dryRun = true; break;
        case "--method": method = args[++i]; break;
        case "--world": world = args[++i]; break;
        case "--context-root": contextRoot = Path.GetFullPath(args[++i]); break;
        default: Console.Error.WriteLine($"Unknown option: {args[i]}"); return 2;
    }
if (string.IsNullOrWhiteSpace(world)) { Console.Error.WriteLine("Missing required option: --world WORLD"); return 2; }
var result = CSharpToSegTranspiler.Transpile(input, File.ReadAllText(input), partial, method, world, contextRoot);
Console.WriteLine($"file: {input}");
Console.WriteLine($"status: {(result.IsFullyTranslated ? "TRANSLATED" : partial ? "PARTIAL" : "UNSUPPORTED")}");
Console.WriteLine($"context-files: {result.ContextFileCount}");
Console.WriteLine($"context-parse-ms: {result.ContextParseMilliseconds}");
Console.WriteLine($"context-compilation-ms: {result.ContextCompilationMilliseconds}");
Console.WriteLine($"context-managed-memory: {result.ContextManagedMemoryBytes}");
Console.WriteLine($"project-discovery-ms: {result.ProjectDiscoveryMilliseconds}");
Console.WriteLine($"project-load-ms: {result.ProjectLoadMilliseconds}");
Console.WriteLine($"project-reference-load-ms: {result.ProjectReferenceLoadMilliseconds}");
foreach (var group in result.Units.GroupBy(x => x.Status).OrderBy(x => x.Key)) Console.WriteLine($"units {group.Key}: {group.Count()}");
if (audit)
    foreach (var unit in result.Units)
    {
        Console.WriteLine($"unit {unit.Id} {unit.Status} {unit.Path}:{unit.Line}-{unit.EndLine}");
        foreach (var diagnostic in unit.Diagnostics)
            Console.WriteLine($"  unit-diagnostic {diagnostic.Status}: {diagnostic.Path}:{diagnostic.Line}: {diagnostic.Reason}");
    }
foreach (var d in result.Diagnostics) Console.WriteLine($"{d.Status}: {d.Path}:{d.Line}: {d.Reason}");
if (!audit && output != null && !dryRun)
{
    if (Directory.Exists(output)) output = Path.Combine(output, Path.GetFileNameWithoutExtension(input) + ".seg");
    File.WriteAllText(output, result.Text);
}
else if (!audit && output == null && !dryRun) Console.Write(result.Text);
return result.IsFullyTranslated ? 0 : 1;
