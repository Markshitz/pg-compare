namespace PgCompare.Engine;

public static class DependencyOrder
{
    public static List<string> Sort(IEnumerable<string> nodes, IEnumerable<(string Dependent, string DependsOn)> edges, out List<string> cyclic)
    {
        var unique = nodes.Distinct(StringComparer.Ordinal).ToList();
        var incoming = unique.ToDictionary(node => node, _ => 0, StringComparer.Ordinal);
        var outgoing = unique.ToDictionary(node => node, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var (dependent, dependsOn) in edges)
        {
            if (!incoming.ContainsKey(dependent) || !incoming.ContainsKey(dependsOn)) continue;
            outgoing[dependsOn].Add(dependent);
            incoming[dependent]++;
        }
        var ready = new Queue<string>(unique.Where(node => incoming[node] == 0).OrderBy(node => node, StringComparer.Ordinal));
        var ordered = new List<string>();
        while (ready.Count > 0)
        {
            var node = ready.Dequeue();
            ordered.Add(node);
            foreach (var next in outgoing[node].OrderBy(item => item, StringComparer.Ordinal))
            {
                incoming[next]--;
                if (incoming[next] == 0) ready.Enqueue(next);
            }
        }
        cyclic = unique.Where(node => !ordered.Contains(node)).OrderBy(node => node, StringComparer.Ordinal).ToList();
        return ordered;
    }
}
