using TransitiveRefsLeaf;

namespace TransitiveRefsMid;

public static class MidFactory
{
    public static LeafValue Make(int n) => new("mid", n + 1);
}
