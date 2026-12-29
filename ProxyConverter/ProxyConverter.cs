using ServiceLib;
using ServiceLib.Enums;
using ServiceLib.Handler;
using ServiceLib.Handler.Fmt;
using ServiceLib.Manager;
using ServiceLib.Models.Configs;
using ServiceLib.Models.CoreConfigs;
using ServiceLib.Models.Dto;
using ServiceLib.Models.Entities;
using ServiceLib.Services.CoreConfig;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

public static class ProxyConverter
{
	/// <summary>
	/// Main execution pipeline for transforming proxy URLs into Xray/SingBox configs.
	/// </summary>
	public static async Task RunAsync(Options opts)
	{
		var urls = await GetUrlsAsync(opts);

		if (urls.Count == 0)
		{
			Console.Error.WriteLine("Error: empty input. Use positional arguments or flags --input-*.");
			WriteOutput(new JsonObject(), opts.Output);
			return;
		}

		ECoreType coreType = ECoreType.Xray;
		if (opts.CoreType == CoreType.singbox)
			coreType = ECoreType.sing_box;

		JsonObject outputObj = new JsonObject();
		int currentPort = opts.StartPort;

		foreach (var url in urls)
		{
			JsonNode? configNode = null;

			try
			{
				Config appConfig = ConfigHandler.LoadConfig();
				// Both core config generators read local ports from AppManager.Instance
				InitAppManagerMinimal(appConfig);
				ProfileItem? profile = await AddBatchServersCommonStripped(appConfig, coreType, url);

				if (profile != null)
				{

					dynamic service = null;

					if (opts.CoreType == CoreType.xray)
					{
						CoreConfigContext context = new CoreConfigContext
						{
							Node = profile,
							RunCoreType = coreType,
							AppConfig = appConfig
						};
						service = new CoreConfigV2rayService(context);
					}
					else
					{
						CoreConfigContext context = new CoreConfigContext
						{
							Node = profile,
							RunCoreType = coreType,
							AppConfig = appConfig,
							RoutingItem = new RoutingItem { DomainStrategy4Singbox = "" }
						};
						service = new CoreConfigSingboxService(context);
					}

					RetResult result = service.GenerateClientConfigContent();

					string configStr = result.Data.ToString();

					// Parse into JsonNode to allow port modification and compact serialization
					configNode = JsonNode.Parse(configStr);

					// Increment and assign ports if enabled
					if (configNode is JsonObject configObj)
					{
						if (opts.ChangePorts)
						{
							if (configObj["inbounds"] is JsonArray inbounds &&
								inbounds.Count > 0 &&
								inbounds[0] is JsonObject inbound)
							{
								inbound["port"] = currentPort;
								currentPort++;
							}
						}
						if (opts.CoreType == CoreType.singbox)
							configObj.Remove("experimental");
					}
				}
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"Exception for {url}: {ex.Message}");
				configNode = null; // Ensure null is assigned on failure
			}

			if (opts.OnlyOutbounds && configNode != null)
				outputObj[url] = configNode["outbounds"][0].DeepClone();
			else
				outputObj[url] = configNode;
		}

		WriteOutput(outputObj, opts.Output);
	}

	private static void InitAppManagerMinimal(Config config)
	{
		var instance = AppManager.Instance;

		var field = typeof(AppManager).GetField("_config", BindingFlags.NonPublic | BindingFlags.Instance);
		field?.SetValue(instance, config);
	}

	private static async Task<ProfileItem?> AddBatchServersCommonStripped(Config config, ECoreType coreType, string strData)
	{
		if (string.IsNullOrEmpty(strData)) return null;

		ProfileItem? profileItem;
		if (strData.TrimStart().StartsWith(Global.InnerUriProtocol, StringComparison.OrdinalIgnoreCase))
		{
			// v2rayN internal export format (v2rayn://<type>/<base64-json>)
			profileItem = InnerFmt.Resolve(strData, string.Empty)?.FirstOrDefault();
		}
		else
		{
			profileItem = FmtHandler.ResolveConfig(strData, out _);
		}
		if (profileItem is null) return null;

		profileItem.CoreType = coreType;
		profileItem.Subid = null;
		profileItem.IsSub = false;

		var addStatus = profileItem.ConfigType switch
		{
			EConfigType.VMess => await ConfigHandler.AddVMessServer(config, profileItem, false),
			EConfigType.Shadowsocks => await ConfigHandler.AddShadowsocksServer(config, profileItem, false),
			EConfigType.SOCKS => await ConfigHandler.AddSocksServer(config, profileItem, false),
			EConfigType.Trojan => await ConfigHandler.AddTrojanServer(config, profileItem, false),
			EConfigType.VLESS => await ConfigHandler.AddVlessServer(config, profileItem, false),
			EConfigType.Hysteria2 => await ConfigHandler.AddHysteria2Server(config, profileItem, false),
			EConfigType.TUIC => await ConfigHandler.AddTuicServer(config, profileItem, false),
			EConfigType.WireGuard => await ConfigHandler.AddWireguardServer(config, profileItem, false),
			EConfigType.Anytls => await ConfigHandler.AddAnytlsServer(config, profileItem, false),
			EConfigType.Naive => await ConfigHandler.AddNaiveServer(config, profileItem, false),
			EConfigType.HTTP => await ConfigHandler.AddHttpServer(config, profileItem, false),
			EConfigType.MASQUE => await ConfigHandler.AddMasqueServer(config, profileItem, false),
			_ => -1,
		};

		return profileItem;
	}

	/// <summary>
	/// Consolidates URL extraction from files, stdin, or CLI arguments.
	/// </summary>
	private static async Task<List<string>> GetUrlsAsync(Options opts)
	{
		var urls = new List<string>();

		// Load positional arguments initially
		if (opts.Urls != null)
		{
			urls.AddRange(opts.Urls);
		}

		// Flags override positional arguments (retaining original logic)
		if (!string.IsNullOrEmpty(opts.InputLines))
		{
			urls.Clear();
			urls.AddRange(await ReadLinesAsync(opts.InputLines));
		}
		else if (!string.IsNullOrEmpty(opts.InputJson))
		{
			urls.Clear();
			urls.AddRange(await ReadJsonArrayAsync(opts.InputJson));
		}

		// Return only non-empty lines
		return urls.Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
	}

	private static async Task<IEnumerable<string>> ReadLinesAsync(string path)
	{
		var lines = new List<string>();

		if (path == "-")
		{
			string? line;
			while ((line = await Console.In.ReadLineAsync()) != null)
			{
				lines.Add(line.Trim());
			}
		}
		else
		{
			if (!File.Exists(path))
			{
				Console.Error.WriteLine($"Error: input file does not exist: {path}");
				return lines;
			}
			var fileLines = await File.ReadAllLinesAsync(path);
			lines.AddRange(fileLines.Select(l => l.Trim()));
		}

		return lines;
	}

	private static async Task<IEnumerable<string>> ReadJsonArrayAsync(string path)
	{
		var urls = new List<string>();
		string jsonText;

		if (path == "-")
		{
			jsonText = await Console.In.ReadToEndAsync();
		}
		else
		{
			if (!File.Exists(path))
			{
				Console.Error.WriteLine($"Error: input file does not exist: {path}");
				return urls;
			}
			jsonText = await File.ReadAllTextAsync(path);
		}

		try
		{
			var jsonNode = JsonNode.Parse(jsonText);
			if (jsonNode is JsonArray arr)
			{
				urls.AddRange(arr
					.Where(item => item?.GetValueKind() == JsonValueKind.String)
					.Select(item => item!.GetValue<string>()));
			}
			else
			{
				Console.Error.WriteLine("Error: JSON-input must be a string array.");
			}
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"Error while parsing JSON: {ex.Message}");
		}

		return urls;
	}

	private static void WriteOutput(JsonObject outputObj, string? outputPath)
	{
		// WriteIndented = false ensures minified output as required
		var options = new JsonSerializerOptions { WriteIndented = false };
		string jsonOutput = outputObj.ToJsonString(options);

		if (string.IsNullOrEmpty(outputPath) || outputPath == "-")
		{
			Console.WriteLine(jsonOutput);
		}
		else
		{
			File.WriteAllText(outputPath, jsonOutput);
		}
	}
}