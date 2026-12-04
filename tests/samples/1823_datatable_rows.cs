// A DataTable in use does not compile the XML serializers into the program (its class is annotated for Clone, #583).
using System;
using System.Data;

using var table = new DataTable("people");
table.Columns.Add("id", typeof(int));
table.Columns.Add("name", typeof(string));
table.Rows.Add(2, "b");
table.Rows.Add(1, "a");
foreach (DataRow row in table.Rows) Console.WriteLine($"{row["id"]} {row["name"]}");
foreach (DataRow row in table.Select("id > 0", "id ASC")) Console.WriteLine($"{row["id"]} {row["name"]}");
