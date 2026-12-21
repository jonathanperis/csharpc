namespace TransitiveRefsLeaf;

public readonly record struct LeafValue(string Tag, int Number)
{
    public string Describe() => $"{Tag}:{Number}";
}
