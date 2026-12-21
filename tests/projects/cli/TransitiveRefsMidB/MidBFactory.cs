using TransitiveRefsLeaf;

namespace TransitiveRefsMidB;

public static class MidBFactory
{
    public static LeafValue Wrap(LeafValue value) => value with { Tag = value.Tag + "+b" };
}
