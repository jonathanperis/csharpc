using System;
using TransitiveRefsLeaf;
using TransitiveRefsMid;
using TransitiveRefsMidB;

LeafValue direct = new("direct", 7);
LeafValue fromMid = MidFactory.Make(41);
LeafValue fromDiamond = MidBFactory.Wrap(fromMid);
Console.WriteLine($"{direct.Describe()} | {fromMid.Describe()} | {fromDiamond.Describe()}");
