// Non-generic builtin interface dispatch on string (ICloneable, IComparable, IEnumerable) and 1-D arrays (ICloneable),
// plus DataTable.Clone / DataTable.Copy / DataSet.Clone (#673, #583).
using System;
using System.Collections;
using System.Data;

// 1. string as ICloneable, IComparable, IEnumerable
object sObj = "hello";
ICloneable sCloneable = (ICloneable)sObj;
object sCloned = sCloneable.Clone();
Console.WriteLine($"str clone same={ReferenceEquals(sObj, sCloned)} val={sCloned}");

IComparable sComp = (IComparable)sObj;
Console.WriteLine($"str cmp null={Math.Sign(sComp.CompareTo(null))} same={Math.Sign(sComp.CompareTo("hello"))} lt={Math.Sign(sComp.CompareTo("world"))} gt={Math.Sign(sComp.CompareTo("alpha"))}");
try
{
    sComp.CompareTo(42);
    Console.WriteLine("unexpected");
}
catch (ArgumentException ex)
{
    Console.WriteLine($"str cmp bad={ex.GetType().Name}: {ex.Message}");
}

IEnumerable sEnum = (IEnumerable)sObj;
string chars = "";
foreach (object ch in sEnum) chars += ch;
Console.WriteLine($"str enum={chars}");

// 2. 1-D value-type and reference-type arrays as ICloneable (runtime element type preserved)
int[] nums = [10, 20, 30];
int[] numsClone = (int[])((ICloneable)(object)nums).Clone();
nums[0] = 99;
Console.WriteLine($"int[] clone={string.Join(",", numsClone)} same={ReferenceEquals(nums, numsClone)}");

string[] words = ["one", "two"];
object wordsCloneObj = ((ICloneable)(object)words).Clone();
string[] wordsClone = (string[])wordsCloneObj;
words[0] = "changed";
Console.WriteLine($"string[] clone={string.Join(",", wordsClone)} type={wordsCloneObj.GetType().Name} same={ReferenceEquals(words, wordsClone)}");

// 3. DataTable.Clone, DataTable.Copy (including byte[] and string columns), and DataSet.Clone
using var table = new DataTable("people");
table.Columns.Add("id", typeof(int));
table.Columns.Add("name", typeof(string));
table.Columns.Add("tag", typeof(byte[]));
table.Rows.Add(1, "Ada", new byte[] { 1, 2 });
table.Rows.Add(2, "Grace", new byte[] { 3, 4 });

using var cloned = table.Clone();
Console.WriteLine($"dt clone: {cloned.TableName} cols={cloned.Columns.Count} rows={cloned.Rows.Count}");

using var copied = table.Copy();
Console.WriteLine($"dt copy: {copied.TableName} cols={copied.Columns.Count} rows={copied.Rows.Count}");
foreach (DataRow r in copied.Rows)
{
    var bytes = (byte[])r["tag"];
    Console.WriteLine($"  {r["id"]} {r["name"]} [{string.Join(",", bytes)}]");
}

using var ds = new DataSet("org");
ds.Tables.Add(table);
using var dsClone = ds.Clone();
Console.WriteLine($"ds clone: {dsClone.DataSetName} tables={dsClone.Tables.Count} t0={dsClone.Tables[0].TableName} rows={dsClone.Tables[0].Rows.Count}");
