using IlExplicitLayout;

Console.WriteLine($"sizes: {Probes.SizeOfUnion()} {Probes.SizeOfOuter()} {Probes.SizeOfUnionAligned()} {Probes.SizeOfDisjoint()} {Probes.SizeOfPacked()}");
Console.WriteLine($"union: {Probes.CheckUnionOverlay()}");
Console.WriteLine($"other: {Probes.CheckAlignedAndPacked()}");
