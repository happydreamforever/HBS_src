using System;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using OfficeOpenXml;
using UCS.Core;
using UCS.Files.CSV_Logic;

namespace UCS.Logic.Manager;

public class BaseEditorManager
{
	private string[,] csvData;

	private JArray GameObjectList;

	public string ParamSeparator;

	public int ObstaclesStartAt;

	public int DecosStartAt;

	public JObject NameData;

	public BaseEditorManager()
	{
		JObject jObject = JObject.Parse(File.ReadAllText("Config/base_editor_config.jsonc"));
		ParamSeparator = jObject.Value<string>("ParamSeparator");
		ObstaclesStartAt = jObject.Value<int>("ObstaclesStartAt");
		DecosStartAt = jObject.Value<int>("DecosStartAt");
		NameData = jObject.Value<JObject>("NameData");
	}

	public string Load(string file_path)
	{
		csvData = ReadExcel(file_path);
		GameObjectList = new JArray();
		for (int i = 0; i < csvData.GetLength(0); i++)
		{
			for (int j = 0; j < csvData.GetLength(1); j++)
			{
				string[] array = csvData[i, j].Split(new string[] { ParamSeparator }, StringSplitOptions.None);
				if (array.Length == 0)
				{
					continue;
				}
				if (NameData.Property(array[0]) != null)
				{
					int num = NameData.Value<int>(array[0]);
					int num2 = CSVManager.Tables.GetWithGlobalID(num).LevelCount - 1;
					if (array.Length == 2)
					{
						try
						{
							num2 = Convert.ToInt32(array[1]);
						}
						catch (FormatException)
						{
							Logger.WriteError($"读取 {file_path} 时，第{j + 1}行第{i + 1}列的 ParamArray[1] 不是 整数！");
							return "";
						}
					}
					GameObjectList.Add(new JObject
					{
						{ "data", num },
						{ "x", j },
						{ "y", i },
						{ "lvl", num2 }
					});
					continue;
				}
				if (array.Length == 2 && (array[0].Equals("DEF") || array[0].Equals("ATK")))
				{
					string text = array[0];
					if (1 == 0)
					{
					}
					int num3;
					if (!(text == "DEF"))
					{
						if (!(text == "ATK"))
						{
							throw new BaseEditorException("如果你看到了这个错误，那不可能有这样的如果。");
						}
						num3 = 7;
					}
					else
					{
						num3 = 5;
					}
					if (1 == 0)
					{
					}
					int num4 = num3;
					int num5;
					try
					{
						num5 = Convert.ToInt32(array[1]);
					}
					catch (FormatException)
					{
						Logger.WriteError($"读取 {file_path} 时，第{j + 1}行第{i + 1}列的 ParamArray[1] 不是 整数！");
						return "";
					}
					GameObjectList.Add(new JObject
					{
						{ "data", 1000041 },
						{ "x", j },
						{ "y", i },
						{ "lvl", 0 },
						{
							"artifact",
							new JObject
							{
								{ "a", num4 },
								{ "b", num5 },
								{ "s", -1 }
							}
						}
					});
					continue;
				}
				try
				{
					int num6 = Convert.ToInt32(array[0]);
					if (num6 >= 100 && num6 < 1100)
					{
						int num7 = num6 - 100 + 1000000;
						int num8 = CSVManager.Tables.GetWithGlobalID(num6 - 100 + 1000000).LevelCount - 1;
						GameObjectList.Add(new JObject
						{
							{ "data", num7 },
							{ "x", j },
							{ "y", i },
							{ "lvl", num8 }
						});
					}
					if (num6 >= 10000)
					{
						int num9 = num6 / 10000 - 100 + 1000000;
						int num10 = num6 & 0x2710;
						GameObjectList.Add(new JObject
						{
							{ "data", num9 },
							{ "x", j },
							{ "y", i },
							{ "lvl", num10 }
						});
					}
					if (num6 >= ObstaclesStartAt && num6 < ObstaclesStartAt + 1000)
					{
						GameObjectList.Add(new JObject
						{
							{
								"data",
								num6 - ObstaclesStartAt + 8000000
							},
							{ "x", j },
							{ "y", i },
							{ "lvl", 0 }
						});
					}
					if (num6 >= DecosStartAt && num6 < DecosStartAt + 1000)
					{
						GameObjectList.Add(new JObject
						{
							{
								"data",
								num6 - DecosStartAt + 18000000
							},
							{ "x", j },
							{ "y", i },
							{ "lvl", 0 }
						});
					}
				}
				catch (FormatException)
				{
				}
			}
		}
		Logger.WriteDebug_BaseGenerator($"开始将GameObjects分门别类，共 {GameObjectList.Count} 个...");
		JObject jObject = new JObject
		{
			{
				"buildings",
				new JArray()
			},
			{
				"traps",
				new JArray()
			},
			{
				"obstacles",
				new JArray()
			},
			{
				"decos",
				new JArray()
			}
		};
		for (int k = 0; k < GameObjectList.Count; k++)
		{
			int num11 = GameObjectList[k].Value<int>("data");
			int num12 = GameObjectList[k].Value<int>("lvl");
			switch (num11 / 1000000)
			{
			case 1:
				if (((Buildings)CSVManager.Tables.GetWithGlobalID(num11)).ProducesResource != null)
				{
					GameObjectList[k]["res_time"] = 0;
				}
				if (((Buildings)CSVManager.Tables.GetWithGlobalID(num11)).BuildingClass.Equals("Artifact") && ((JObject)GameObjectList[k]).Property("artifact") == null)
				{
					Logger.WriteDebug_BaseGenerator("检测到无 artifact 的神像，已跳过。");
				}
				else
				{
					((JArray)jObject["buildings"]).Add(GameObjectList[k]);
				}
				break;
			case 12:
				((JArray)jObject["traps"]).Add(GameObjectList[k]);
				break;
			case 8:
				((JArray)jObject["obstacles"]).Add(GameObjectList[k]);
				break;
			case 18:
				((JArray)jObject["decos"]).Add(GameObjectList[k]);
				break;
			default:
				throw new Exception($"Unknown GameObject Id {num11}");
			}
		}
		Logger.WriteDebug_BaseGenerator("GameObjects分类完成！");
		return jObject.ToString();
	}

	public static void XlsxTest()
	{
		string[,] arr = ReadExcel("Config/xlsx/xlsx_test.xlsx");
		string value = Stringify2DArray(arr);
		Logger.WriteDebug("===Xlsx Test===");
		Console.WriteLine(value);
	}

	private static string Stringify2DArray(string[,] arr)
	{
		StringBuilder stringBuilder = new StringBuilder();
		int length = arr.GetLength(0);
		int length2 = arr.GetLength(1);
		for (int i = 0; i < length; i++)
		{
			for (int j = 0; j < length2; j++)
			{
				stringBuilder.Append(arr[i, j]);
				if (j + 1 != length2)
				{
					stringBuilder.Append(",");
				}
			}
			if (i + 1 != length)
			{
				stringBuilder.Append("\n");
			}
		}
		return stringBuilder.ToString();
	}

	private static string[,] ReadExcel(string file_path, int sheet_index = 0)
	{
		FileInfo newFile = new FileInfo(file_path);
		using ExcelPackage excelPackage = new ExcelPackage(newFile);
		Logger.WriteDebug($"Worksheet count: {excelPackage.Workbook.Worksheets.Count}");
		// EPPlus versions differ in whether the indexer starts at zero or one.
		ExcelWorksheet excelWorksheet = excelPackage.Workbook.Worksheets.ElementAt(sheet_index);
		int rows = excelWorksheet.Dimension.Rows;
		int columns = excelWorksheet.Dimension.Columns;
		string[,] array = new string[rows, columns];
		for (int i = 1; i <= rows; i++)
		{
			for (int j = 1; j <= columns; j++)
			{
				if (excelWorksheet.Cells[i, j].Value != null)
				{
					array[i - 1, j - 1] = excelWorksheet.Cells[i, j].Value.ToString();
				}
			}
		}
		return array;
	}
}
