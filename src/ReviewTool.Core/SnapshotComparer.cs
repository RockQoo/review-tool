namespace ReviewTool.Core;

// 기준 분석(수정 전)과 지금 분석(수정 후)의 구조 비교. 텍스트 diff 가 아니라
// "진입점·함수·호출 관계가 어떻게 바뀌었나"를 본다. AI 가 고친 뒤 의도하지 않은 흐름 변화를 찾는 용도.
public static class SnapshotComparer
{
    public sealed record FunctionRef(string Key, string Name, string File, Int32 Line, string? NodeId);

    public sealed record CompareResult(
        IReadOnlyList<string> ConditionWarnings,
        IReadOnlyList<string> AddedEntries,
        IReadOnlyList<string> RemovedEntries,
        IReadOnlyList<FunctionRef> AddedFunctions,
        IReadOnlyList<FunctionRef> RemovedFunctions,
        IReadOnlyList<FunctionRef> BodyChangedFunctions,
        IReadOnlyList<(FunctionRef Before, FunctionRef After)> SignatureChangedFunctions,
        IReadOnlyList<(FunctionRef Before, FunctionRef After)> RenameCandidates,
        IReadOnlyList<(string From, string To)> AddedCalls,
        IReadOnlyList<(string From, string To)> RemovedCalls)
    {
        public bool HasChanges =>
            AddedEntries.Count + RemovedEntries.Count + AddedFunctions.Count + RemovedFunctions.Count +
            BodyChangedFunctions.Count + SignatureChangedFunctions.Count + AddedCalls.Count + RemovedCalls.Count > 0;
    }

    public static readonly string[] Limits =
    [
        "\"차이 없음\"은 \"안전\"도 \"테스트 통과\"도 아닙니다. 분석이 본 범위 안의 구조만 비교합니다.",
        "진입점에서 닿는 함수만 비교합니다. 아무 진입점에서도 부르지 않는 함수의 변화는 나오지 않습니다.",
        "이름 변경 후보는 본문이 같은 삭제·추가 쌍일 뿐 자동으로 확정하지 않습니다.",
    ];

    public static CompareResult Compare(TraceGraph before, TraceGraph after)
    {
        var shouldCompareBodies =
            before.FingerprintVersion == after.FingerprintVersion && before.FingerprintVersion > 0;
        var warnings = ConditionWarnings(before, after, shouldCompareBodies);
        var beforeEntries = before.EntryPoints.Select(e => EntryKey(before, e)).ToHashSet();
        var afterEntries = after.EntryPoints.Select(e => EntryKey(after, e)).ToHashSet();
        // 시그니처는 양쪽 모두 있을 때만 열쇠에 쓴다. 한쪽이 옛 결과면 전부 "시그니처 변경"으로 보이는 것을 막는다.
        var shouldUseSignature = shouldCompareBodies && HasSignatures(before) && HasSignatures(after);
        var beforeFunctions = Functions(before, shouldUseSignature);
        var afterFunctions = Functions(after, shouldUseSignature);
        var addedFunctions = afterFunctions.Keys.Except(beforeFunctions.Keys).Select(k => afterFunctions[k]).ToList();
        var removedFunctions =
            beforeFunctions.Keys.Except(afterFunctions.Keys).Select(k => beforeFunctions[k]).ToList();
        var bodyChangedFunctions = BodyChanged(before, after, beforeFunctions, afterFunctions, shouldCompareBodies);
        var signatureChangedFunctions = PairSignatureChanges(removedFunctions, addedFunctions);
        var renames = RenameCandidates(before, after, removedFunctions, addedFunctions);
        var (addedCalls, removedCalls) = CallChanges(before, after, beforeFunctions, afterFunctions);

        return new CompareResult(
            warnings,
            afterEntries.Except(beforeEntries).Order().ToList(),
            beforeEntries.Except(afterEntries).Order().ToList(),
            addedFunctions.OrderBy(f => f.Name).ToList(),
            removedFunctions.OrderBy(f => f.Name).ToList(),
            bodyChangedFunctions,
            signatureChangedFunctions,
            renames,
            addedCalls, removedCalls);
    }

    private static List<FunctionRef> BodyChanged(TraceGraph before, TraceGraph after,
                                                 Dictionary<string, FunctionRef> beforeFunctions,
                                                 Dictionary<string, FunctionRef> afterFunctions,
                                                 bool shouldCompareBodies) =>
        beforeFunctions.Keys.Intersect(afterFunctions.Keys)
            .Where(k => shouldCompareBodies && before.Nodes[beforeFunctions[k].NodeId!].BodyHash.Length > 0 &&
                        before.Nodes[beforeFunctions[k].NodeId!].BodyHash !=
                        after.Nodes[afterFunctions[k].NodeId!].BodyHash)
            .Select(k => afterFunctions[k]).OrderBy(f => f.Name).ToList();

    // 호출은 함수 열쇠(오버로드·파일 구분)로 비교하고, 화면에 낼 때만 읽기 쉬운 이름으로 바꾼다
    private static (List<(string, string)> Added, List<(string, string)> Removed) CallChanges(
        TraceGraph before, TraceGraph after, Dictionary<string, FunctionRef> beforeFunctions,
        Dictionary<string, FunctionRef> afterFunctions)
    {
        var beforeCalls = Calls(before, beforeFunctions);
        var afterCalls = Calls(after, afterFunctions);
        var displayNames = Display(beforeFunctions.Values.Concat(afterFunctions.Values));
        return (Readable(displayNames, afterCalls.Except(beforeCalls)),
                Readable(displayNames, beforeCalls.Except(afterCalls)));
    }

    // 비교 조건이 달라 차이를 그대로 믿기 어려운 경우
    private static List<string> ConditionWarnings(TraceGraph before, TraceGraph after, bool shouldCompareBodies)
    {
        var warnings = new List<string>();
        if (!string.Equals(before.RootDirectory, after.RootDirectory, StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add($"분석한 폴더가 다릅니다: {before.RootDirectory} → {after.RootDirectory}");
        }
        if (before.ConfigHash.Length > 0 && before.ConfigHash != after.ConfigHash)
        {
            warnings.Add("대상 설정(범위·진입점 규칙 등)이 바뀌었습니다. 차이 중 일부는 코드가 아니라 설정 때문일 수 있습니다.");
        }
        if (before.AnalyzerVersion != after.AnalyzerVersion)
        {
            warnings.Add($"분석기 버전이 다릅니다({before.AnalyzerVersion} → {after.AnalyzerVersion}).");
        }
        if (!shouldCompareBodies)
        {
            warnings.Add("기준 분석의 본문 지문 방식이 지금과 다릅니다(이전 버전). 본문 변경은 비교하지 않았습니다. 다시 기준을 저장하세요.");
        }
        return warnings;
    }

    // 같은 이름이 하나 지워지고 하나 생겼으면 시그니처 변경으로 묶는다(묶은 것은 두 목록에서 뺀다)
    private static List<(FunctionRef, FunctionRef)> PairSignatureChanges(List<FunctionRef> removedFunctions,
                                                                         List<FunctionRef> addedFunctions)
    {
        var signatureChangedFunctions = new List<(FunctionRef, FunctionRef)>();
        foreach (var sameNameRemovals in removedFunctions.GroupBy(r => r.Name).ToList())
        {
            var sameNameAdditions = addedFunctions.Where(a => a.Name == sameNameRemovals.Key).ToList();
            if (sameNameRemovals.Count() == 1 && sameNameAdditions.Count == 1)
            {
                signatureChangedFunctions.Add((sameNameRemovals.First(), sameNameAdditions[0]));
                removedFunctions.Remove(sameNameRemovals.First());
                addedFunctions.Remove(sameNameAdditions[0]);
            }
        }
        return signatureChangedFunctions;
    }

    // 본문이 똑같은 삭제·추가 쌍 = 이름 변경 후보(확정하지 않음)
    private static List<(FunctionRef, FunctionRef)> RenameCandidates(TraceGraph before, TraceGraph after,
                                                                     List<FunctionRef> removedFunctions,
                                                                     List<FunctionRef> addedFunctions)
    {
        var renames = new List<(FunctionRef, FunctionRef)>();
        foreach (var r in removedFunctions)
        {
            var hash = before.Nodes[r.NodeId!].BodyHash;
            var sameBodyAdditions =
                addedFunctions.Where(a => hash.Length > 0 &&
                            IsSameBodyIgnoringName(before.Nodes[r.NodeId!], after.Nodes[a.NodeId!])).ToList();
            if (sameBodyAdditions.Count == 1)
            {
                renames.Add((r, sameBodyAdditions[0]));
            }
        }
        return renames;
    }

    private static List<(string, string)> Readable(Dictionary<string, string> displayNames,
                                                   IEnumerable<(string From, string To)> calls) =>
        calls.Select(c => (Show(displayNames, c.From), Show(displayNames, c.To)))
            .OrderBy(c => c.Item1).ThenBy(c => c.Item2).ToList();

    private static string Show(Dictionary<string, string> displayNames, string key) =>
        displayNames.TryGetValue(key, out var d) ? d
        : key.StartsWith("ext:", StringComparison.Ordinal) ? key["ext:".Length..] : key;

    // 이름이 겹치지 않으면 이름만, 겹치면(오버로드·파일별 static) 시그니처나 파일을 붙인다
    private static Dictionary<string, string> Display(IEnumerable<FunctionRef> functions)
    {
        var uniqueFunctions =
            functions.GroupBy(f => f.Key).Select(sameKeyFunctions => sameKeyFunctions.First()).ToList();
        var nameCounts = uniqueFunctions.GroupBy(f => f.Name)
            .ToDictionary(sameNameFunctions => sameNameFunctions.Key, sameNameFunctions => sameNameFunctions.Count());
        return uniqueFunctions.ToDictionary(f => f.Key, f => nameCounts[f.Name] == 1
                                                     ? f.Name
                                                     : $"{f.Name} [{f.Key[(f.Name.Length + 1)..]}]");
    }

    private static string EntryKey(TraceGraph g, EntryPoint e) => $"{e.Group} · {e.Label} ({g.Nodes[e.NodeId].Name})";

    // 비교 단위: 범위 안의 함수. 열쇠 = 한정 이름 + 시그니처(오버로드 구분). 줄 번호는 쓰지 않는다(위에 코드가 늘면 다 바뀜).
    private static bool HasSignatures(TraceGraph g) =>
        g.Nodes.Values.Where(n => n.Kind != NodeKind.External).All(n => n.Signature.Length > 0);

    // 열쇠 = 이름|시그니처. 같은 열쇠가 둘 이상이면(다른 .cpp 의 같은 static 함수 등) 파일을, 그래도 겹치면 줄을 붙인다.
    // 조용히 하나를 버리지 않는다.
    private static Dictionary<string, FunctionRef> Functions(TraceGraph g, bool shouldUseSignature)
    {
        var keyedFunctions = new Dictionary<string, FunctionRef>();
        var internals = g.Nodes.Values.Where(n => n.Kind != NodeKind.External).ToList();
        foreach (var sameKeyNodes in internals.GroupBy(n => $"{n.Name}|{(shouldUseSignature ? n.Signature : n.File)}"))
        {
            var hasDuplicates = sameKeyNodes.Count() > 1;
            foreach (var n in sameKeyNodes)
            {
                var key = hasDuplicates ? $"{sameKeyNodes.Key}|{n.File}" : sameKeyNodes.Key;
                if (!keyedFunctions.TryAdd(key, new FunctionRef(key, n.Name, n.File, n.StartLine, n.Id)))
                {
                    key = $"{key}:{n.StartLine}";
                    keyedFunctions.TryAdd(key, new FunctionRef(key, n.Name, n.File, n.StartLine, n.Id));
                }
            }
        }
        return keyedFunctions;
    }

    private static HashSet<(string From, string To)> Calls(TraceGraph g, Dictionary<string, FunctionRef> functions)
    {
        var nodeKeys = functions.Values.ToDictionary(f => f.NodeId!, f => f.Key);
        string Key(string id) =>
            nodeKeys.TryGetValue(id, out var k) ? k : g.Nodes.TryGetValue(id, out var n) ? "ext:" + n.Name : id;
        return g.Edges.Select(e => (Key(e.From), Key(e.To))).ToHashSet();
    }

    // 지금 함수에 해당하는 기준(수정 전) 함수: 이름이 같고, 시그니처가 있으면 시그니처도 같고, 여럿이면 같은 파일.
    // 확실하지 않으면(같은 이름이 여러 파일에 있고 파일도 다르면) null — 엉뚱한 함수와 비교하지 않는다.
    public static TraceNode? Counterpart(TraceGraph baseline, TraceNode node)
    {
        if (node.Kind == NodeKind.External)
        {
            return null;
        }
        var sameNameNodes =
            baseline.Nodes.Values.Where(n => n.Kind != NodeKind.External && n.Name == node.Name).ToList();
        if (node.Signature.Length > 0 && sameNameNodes.Any(n => n.Signature.Length > 0))
        {
            var sameSignatureNodes = sameNameNodes.Where(n => n.Signature == node.Signature).ToList();
            if (sameSignatureNodes.Count > 0)
            {
                sameNameNodes = sameSignatureNodes;
            }
        }
        return sameNameNodes.Count == 1 ? sameNameNodes[0] : sameNameNodes.FirstOrDefault(n => n.File == node.File);
    }

    // 기준과 본문이 다른가. 지문 방식이 같으면 지문으로(공백·주석만 바뀐 것은 같음), 아니면 정규화한 코드로.
    public static bool HasBodyChanged(TraceGraph baseline, TraceNode before, TraceGraph current, TraceNode after) =>
        baseline.FingerprintVersion == current.FingerprintVersion && before.BodyHash.Length > 0 &&
        after.BodyHash.Length > 0
            ? before.BodyHash != after.BodyHash
            : CodeFingerprint.Normalize(before.Code) != CodeFingerprint.Normalize(after.Code);

    // 이름만 바뀐 함수: 시그니처에서 이름을 뺀 나머지와 본문이 같다
    private static bool IsSameBodyIgnoringName(TraceNode a, TraceNode b)
    {
        static string Strip(TraceNode n)
        {
            var shortName = n.Name.Contains("::")
                ? n.Name[(n.Name.LastIndexOf("::", StringComparison.Ordinal) + 2)..]
                : n.Name;
            return CodeFingerprint.Normalize(n.Code).Replace(shortName, "#");
        }
        return a.Code.Length > 0 && Strip(a) == Strip(b);
    }
}
