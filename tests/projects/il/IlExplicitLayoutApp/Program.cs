using IlExplicitLayout;

Console.WriteLine($"sizes: {Probes.SizeOfUnion()} {Probes.SizeOfOuter()} {Probes.SizeOfUnionAligned()} {Probes.SizeOfDisjoint()} {Probes.SizeOfPacked()} {Probes.SizeOfUnaligned()}");
Console.WriteLine($"union: {Probes.CheckUnionOverlay()}");
Console.WriteLine($"other: {Probes.CheckAlignedAndPacked()}");
Console.WriteLine($"unaligned: {Probes.CheckUnaligned()}");
