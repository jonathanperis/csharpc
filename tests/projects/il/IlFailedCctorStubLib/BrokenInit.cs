namespace IlFailedCctorStub;

public static class BrokenInit
{
    public static int Value;

    static BrokenInit()
    {
        Value = UnsupportedHelper(__arglist(1));
    }

    private static int UnsupportedHelper(__arglist) => 42;
}

public static class Callers
{
    public static int ReadFirst() => BrokenInit.Value;
    public static int ReadSecond() => BrokenInit.Value + 1;
}
