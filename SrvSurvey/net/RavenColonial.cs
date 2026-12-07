using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using SrvSurvey.quests;
using SrvSurvey.units;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace SrvSurvey.game.RavenColonial;

class RavenColonial
{
    private static string colonizationCostsPath = Path.Combine(Application.StartupPath, "colonization-costs2.json");
    public static string uxUri = "https://ravencolonial.com";
    public static string svcUri
    {
        get
        {
            if (!string.IsNullOrEmpty(Game.settings.buildProjectsUrl_TEST))
                return Game.settings.buildProjectsUrl_TEST;
            else if (Debugger.IsAttached && Process.GetProcessesByName("RavenColonial").Length > 0)
                return "https://localhost:7007";
            else
                return "https://ravencolonial.net";
        }
    }

    private static HttpClient client;

    static RavenColonial()
    {
        RavenColonial.client = new HttpClient(Util.getResilienceHandler());
        RavenColonial.client.DefaultRequestHeaders.Add("user-agent", Program.userAgent);
        // so the server only sends quests this build can handle
        RavenColonial.client.DefaultRequestHeaders.Add("rcc-quest-platform", DefQuest.currentPlatformVersion.ToString());
    }

    private string getApiKey(string fid)
    {
        var cmdr = CommanderSettings.LoadCurrentOrLast();
        if (cmdr?.fid != fid)
            cmdr = CommanderSettings.Load(fid, true, null, true);

        return cmdr.rccApiKey!;
    }

    public List<ColonyCost2> loadDefaultCosts()
    {
        var json = File.ReadAllText(colonizationCostsPath);
        var data = JsonConvert.DeserializeObject<List<ColonyCost2>>(json)!;
        return data;
    }

    public async Task<Project?> create(ProjectCreate row)
    {
        var json1 = JsonConvert.SerializeObject(row);
        Game.log($"RCC.create:\r\n{json1}");

        var body = new StringContent(json1, Encoding.Default, "application/json");
        var response = await RavenColonial.client.PutAsync($"{svcUri}/api/project/", body);
        Game.log($"HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}");

        var json2 = await response.Content.ReadAsStringAsync();

        if (response.StatusCode == System.Net.HttpStatusCode.OK)
        {
            return JsonConvert.DeserializeObject<Project>(json2)!;
        }
        else
        {
            Game.log($"RCC.create: failed:\n\t{json2}");
            return null;
        }
    }

    public async Task<Project> updateProject(ProjectUpdate row)
    {
        Game.log($"RCC.update: {row}");

        var json1 = JsonConvert.SerializeObject(row);
        var body = new StringContent(json1, Encoding.Default, "application/json");
        var response = await RavenColonial.client.PostAsync($"{svcUri}/api/project/{Uri.EscapeDataString(row.buildId)}", body);
        Game.log($"HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}");

        var json2 = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            Game.log($"RCC.updateProject'{row.buildId}' failed: HTTP:{(int)response.StatusCode}({response.StatusCode}): {json2}");
        var obj = JsonConvert.DeserializeObject<Project>(json2)!;
        return obj;
    }

    public async Task markComplete(string buildId)
    {
        Game.log($"RCC.markComplete: {buildId}");

        var response = await RavenColonial.client.PostAsync($"{svcUri}/api/project/{Uri.EscapeDataString(buildId)}/complete", null);
        Game.log($"HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}");

        await response.Content.ReadAsStringAsync();
    }

    public async Task linkCmdr(string buildId, string cmdr)
    {
        Game.log($"RCC.link: {cmdr} => {buildId}");

        var response = await RavenColonial.client.PutAsync($"{svcUri}/api/project/{Uri.EscapeDataString(buildId)}/link/{Uri.EscapeDataString(cmdr)}", null);
        Game.log($"HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}");

        await response.Content.ReadAsStringAsync();
    }

    public async Task unlinkCmdr(string buildId, string cmdr)
    {
        Game.log($"RCC.link: {cmdr} => {buildId}");

        var response = await RavenColonial.client.DeleteAsync($"{svcUri}/api/project/{Uri.EscapeDataString(buildId)}/link/{Uri.EscapeDataString(cmdr)}");
        Game.log($"HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}");

        await response.Content.ReadAsStringAsync();
    }

    public async Task assign(string buildId, string cmdr, string commodity)
    {
        Game.log($"RCC.link: {cmdr} => {commodity}=> {buildId}");

        var response = await RavenColonial.client.PutAsync($"{svcUri}/api/project/{Uri.EscapeDataString(buildId)}/assign/{Uri.EscapeDataString(cmdr)}/{Uri.EscapeDataString(commodity)}", null);
        Game.log($"HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}");

        var txt = await response.Content.ReadAsStringAsync();
        Game.log($"HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}: {txt}");
    }

    public async Task unAssign(string buildId, string cmdr, string commodity)
    {
        Game.log($"RCC.link: {cmdr} => {commodity}=> {buildId}");

        var response = await RavenColonial.client.DeleteAsync($"{svcUri}/api/project/{Uri.EscapeDataString(buildId)}/assign/{Uri.EscapeDataString(cmdr)}/{Uri.EscapeDataString(commodity)}");
        Game.log($"HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}");

        var txt = await response.Content.ReadAsStringAsync();
        Game.log($"HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}: {txt}");
    }

    public async Task<Project?> load(long id64, long marketId)
    {
        Game.log($"RCC.load: {id64}/{marketId}");
        try
        {
            var url = $"{svcUri}/api/system/{Uri.EscapeDataString(id64.ToString())}/{Uri.EscapeDataString(marketId.ToString())}";
            Game.log($"RCC.load: {url}");

            var response = await RavenColonial.client.GetAsync(url);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;

            var json = await response.Content.ReadAsStringAsync();
            if (string.IsNullOrEmpty(json)) return null;

            var obj = JsonConvert.DeserializeObject<Project>(json)!;
            return obj;
        }
        catch (Exception ex)
        {
            FormErrorSubmit.Show(ex);
            return null;
        }
    }

    public async Task contribute(string buildId, string cmdr, Dictionary<string, int> diff)
    {
        Game.log(diff.formatWithHeader($"RCC.contribute: {buildId}"));

        var json1 = JsonConvert.SerializeObject(diff);
        var body = new StringContent(json1, Encoding.Default, "application/json");
        var url = $"{svcUri}/api/project/{buildId}/contribute/{Uri.EscapeDataString(cmdr)}";
        var response = await RavenColonial.client.PostAsync(url, body);
        Game.log($"RCC.contribute: HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}");
    }

    public async Task<Dictionary<string, int>> supplyFC(string fid, long marketId, string cargo, int delta)
    {
        return await supplyFC(fid, marketId, new Dictionary<string, int> { { cargo, delta } });
    }

    public async Task<Dictionary<string, int>> supplyFC(string fid, long marketId, Dictionary<string, int> diff)
    {
        Game.log(diff.formatWithHeader($"RCC.supplyFC: {marketId}"));

        var json1 = JsonConvert.SerializeObject(diff);
        var body = new StringContent(json1, Encoding.Default, "application/json");
        body.Headers.addIf("rcc-key", this.getApiKey(fid));
        var url = $"{svcUri}/api/fc/{Uri.EscapeDataString(marketId.ToString())}/cargo";
        var response = await RavenColonial.client.PatchAsync(url, body);
        Game.log($"RCC.supplyFC: HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}");

        var json2 = await response.Content.ReadAsStringAsync();
        var obj = JsonConvert.DeserializeObject<Dictionary<string, int>>(json2)!;
        return obj;
    }

    public async Task<Dictionary<string, int>?> updateCargoFC(string fid, long marketId, Dictionary<string, int> cargo)
    {
        Game.log(cargo.formatWithHeader($"RCC.updateCargoFC: {marketId}"));

        var json1 = JsonConvert.SerializeObject(cargo);
        var body = new StringContent(json1, Encoding.Default, "application/json");
        body.Headers.addIf("rcc-key", this.getApiKey(fid));
        var url = $"{svcUri}/api/fc/{Uri.EscapeDataString(marketId.ToString())}/cargo";
        var response = await RavenColonial.client.PostAsync(url, body);
        Game.log($"HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}");

        var json2 = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            Game.log($"RCC.updateCargoFC: '{marketId}' failed: HTTP:{(int)response.StatusCode}({response.StatusCode}): {json2}");
            return null;
        }
        var obj = JsonConvert.DeserializeObject<Dictionary<string, int>>(json2)!;
        return obj;
    }

    public async Task<FleetCarrier?> getFC(long marketId)
    {
        Game.log($"RCC.getFC: {marketId}");

        var response = await RavenColonial.client.GetAsync($"{svcUri}/api/fc/{Uri.EscapeDataString(marketId.ToString())}");
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            Game.log($"RCC.getFC: HTTP:{(int)response.StatusCode}({response.StatusCode}): failed: {json}");
            return null;
        }

        var obj = JsonConvert.DeserializeObject<FleetCarrier>(json)!;
        return obj;
    }

    public async Task<FleetCarrier?> patchFC(string fid, long marketId, MarketFile? marketFile)
    {
        Game.log($"RCC.setFCMarketOrders: {marketFile?.MarketId}");

        var data = new PatchFC();
        if (marketFile != null)
        {
            data.buying = marketFile.Items
                .Where(x => x.Demand > 0)
                .Select(x => new PatchFC.MarketOrder { name = x.Name.Substring(1).Replace("_name;", ""), price = x.SellPrice, outstanding = x.Demand })
                .ToArray();
            data.selling = marketFile.Items
                .Where(x => x.BuyPrice > 0)
                .Select(x => new PatchFC.MarketOrder { name = x.Name.Substring(1).Replace("_name;", ""), price = x.BuyPrice, total = x.Stock })
                .ToArray();
        }

        if (Game.activeGame?.systemData != null)
        {
            data.systemName = Game.activeGame.systemData.name;
            data.id64 = Game.activeGame.systemData.address;
        }

        var json1 = JsonConvert.SerializeObject(data);
        var body = new StringContent(json1, Encoding.Default, "application/json");
        body.Headers.addIf("rcc-key", this.getApiKey(fid));

        var url = $"{svcUri}/api/fc/{Uri.EscapeDataString(marketId.ToString())}";
        var response = await RavenColonial.client.PatchAsync(url, body);
        if (!response.IsSuccessStatusCode)
        {
            Game.log($"RCC.setFCMarketOrders: HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}");
            return null;
        }

        var json2 = await response.Content.ReadAsStringAsync();
        var obj = JsonConvert.DeserializeObject<FleetCarrier>(json2)!;
        return obj;
    }

    /// <summary>
    /// Replace server FC data with this. (Cargo untouched if it is null)
    /// </summary>
    public async Task<FleetCarrier?> publishFC(string fid, FleetCarrier fc)
    {
        Game.log($"RCC.updateFleetCarrier: {fc}");

        var json1 = JsonConvert.SerializeObject(fc);
        var body = new StringContent(json1, Encoding.Default, "application/json");
        body.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.PutAsync($"{svcUri}/api/fc/{fc.marketId}", body);
        var json2 = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            Game.log($"RCC.publishFC: HTTP:{(int)response.StatusCode}({response.StatusCode}): failed: {json2}");
            return null;
        }
        var obj = JsonConvert.DeserializeObject<FleetCarrier>(json2)!;
        return obj;
    }

    public async Task<FleetCarrier[]> getAllCmdrFCs(string cmdr)
    {
        Game.log($"RCC.getCmdrFCAll: {cmdr}");

        var response = await RavenColonial.client.GetAsync($"{svcUri}/api/cmdr/{Uri.EscapeDataString(cmdr)}/fc/all");
        var json = await response.Content.ReadAsStringAsync();
        var obj = JsonConvert.DeserializeObject<FleetCarrier[]>(json)!;
        return obj;
    }

    public async Task<Project?> getProject(string buildId)
    {
        Game.log($"RCC.getProject: {buildId}");

        var response = await RavenColonial.client.GetAsync($"{svcUri}/api/project/{Uri.EscapeDataString(buildId)}");
        var json = await response.Content.ReadAsStringAsync();
        if (response.StatusCode == System.Net.HttpStatusCode.OK)
            return JsonConvert.DeserializeObject<Project>(json)!;
        else
        {
            Game.log($"RCC.getProject: failed:\n\t{json}");
            return null;
        }
    }

    public async Task<Project?> getProject(long id64, long marketId)
    {
        Game.log($"RCC.getProject: {id64}/{marketId}");

        var response = await RavenColonial.client.GetAsync($"{svcUri}/api/system/{Uri.EscapeDataString(id64.ToString())}/{Uri.EscapeDataString(marketId.ToString())}");
        Game.log($"HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}");

        var json = await response.Content.ReadAsStringAsync();
        if (response.StatusCode == System.Net.HttpStatusCode.OK)
            return JsonConvert.DeserializeObject<Project>(json)!;
        else
        {
            Game.log($"RCC.getProject: failed:\n\t{json}");
            return null;
        }
    }

    public async Task<List<Project>> getCmdrActive(string cmdr)
    {
        Game.log($"RCC.getCmdrActive: {cmdr}");

        var response = await RavenColonial.client.GetAsync($"{svcUri}/api/cmdr/{Uri.EscapeDataString(cmdr)}/active");
        var json = await response.Content.ReadAsStringAsync();
        var obj = JsonConvert.DeserializeObject<List<Project>>(json)!;
        return obj;
    }

    public async Task<string> getPrimary(string cmdr)
    {
        Game.log($"RCC.getPrimary: {cmdr}");

        var response = await RavenColonial.client.GetAsync($"{svcUri}/api/cmdr/{Uri.EscapeDataString(cmdr)}/primary");
        var json = await response.Content.ReadAsStringAsync();
        var obj = JsonConvert.DeserializeObject<string>(json)!;

        return obj;
    }

    public async Task setPrimary(string cmdr, string? buildId)
    {
        Game.log($"RCC.setPrimary: {cmdr} => {buildId}");

        var response = buildId == null
            ? await RavenColonial.client.DeleteAsync($"{svcUri}/api/cmdr/{Uri.EscapeDataString(cmdr)}/primary/")
            : await RavenColonial.client.PutAsync($"{svcUri}/api/cmdr/{Uri.EscapeDataString(cmdr)}/primary/{Uri.EscapeDataString(buildId ?? "")}", null);
        Game.log($"RCC.setPrimary: HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}");
    }

    public async Task<List<string>> getHiddenIDs(string cmdr)
    {
        Game.log($"RCC.getHiddenIDs: {cmdr}");

        var response = await RavenColonial.client.GetAsync($"{svcUri}/api/cmdr/{Uri.EscapeDataString(cmdr)}/hiddenIDs");
        var json = await response.Content.ReadAsStringAsync();
        var obj = JsonConvert.DeserializeObject<List<string>>(json)!;

        return obj;
    }

    public async Task<List<string>> setHiddenIDs(string cmdr, IEnumerable<string> buildIDs)
    {
        Game.log($"RCC.setHiddenIDs: {cmdr} => {string.Join(",", buildIDs)}");

        var json1 = JsonConvert.SerializeObject(buildIDs);
        var body = new StringContent(json1, Encoding.Default, "application/json");
        var response = await RavenColonial.client.PostAsync($"{svcUri}/api/cmdr/{Uri.EscapeDataString(cmdr)}/hiddenIDs", body);
        Game.log($"RCC.setHiddenIDs: HTTP:{(int)response.StatusCode}({response.StatusCode}): {response.ReasonPhrase}");

        var json2 = await response.Content.ReadAsStringAsync();
        var obj = JsonConvert.DeserializeObject<List<string>>(json2)!;

        return obj;
    }

    public async Task<List<SystemSite>> getSystemSites(string nameOrNum)
    {
        Game.log($"RCC.getSystemSites: {nameOrNum}");

        var response = await RavenColonial.client.GetAsync($"{svcUri}/api/v2/system/{Uri.EscapeDataString(nameOrNum)}/sites");
        var json = await response.Content.ReadAsStringAsync();
        var obj = JsonConvert.DeserializeObject<List<SystemSite>>(json)!;
        return obj;
    }

    public async Task<DataRCC?> updateSystem(string fid, string nameOrNum, SitesPut data)
    {
        Game.log($"RCC.updateSystem: {nameOrNum}");
        if (Game.activeGame?.cmdr?.rccApiKey == null)
        {
            // TODO: add some UI somewhere making this obvious
            Game.log($"Missing ApiKey! Cannot update system: {nameOrNum}");
            return null;
        }

        var json1 = JsonConvert.SerializeObject(data);
        var body = new StringContent(json1, Encoding.Default, "application/json");
        body.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.PutAsync($"{svcUri}/api/v2/system/{Uri.EscapeDataString(nameOrNum)}/sites", body);
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            Game.log($"updateSystem '{nameOrNum}' failed: HTTP:{(int)response.StatusCode}({response.StatusCode}): {json}");
            return null;
        }
        var obj = JsonConvert.DeserializeObject<DataRCC>(json);
        return obj;
    }

    public async Task<DataRCC> getSystem(string nameOrNum)
    {
        Game.log($"RCC.getSystemBodies: {nameOrNum}");

        var response = await RavenColonial.client.GetAsync($"{svcUri}/api/v2/system/{Uri.EscapeDataString(nameOrNum)}");
        var json = await response.Content.ReadAsStringAsync();
        var obj = JsonConvert.DeserializeObject<DataRCC>(json)!;
        return obj;
    }

    public async Task<DataRCC> importSystemBodies(string nameOrNum)
    {
        Game.log($"RCC.importSystemBodies: {nameOrNum}");

        var response = await RavenColonial.client.PostAsync($"{svcUri}/api/v2/system/{Uri.EscapeDataString(nameOrNum)}/import/bodies", null);
        var json = await response.Content.ReadAsStringAsync();
        var obj = JsonConvert.DeserializeObject<DataRCC>(json)!;
        return obj;
    }

    public async Task<string> getSystemArchitect(string nameOrNum)
    {
        Game.log($"RCC.getSystemArchitect: {nameOrNum}");

        var response = await RavenColonial.client.GetAsync($"{svcUri}/api/v2/system/{Uri.EscapeDataString(nameOrNum)}/architect");
        var json = await response.Content.ReadAsStringAsync();
        var obj = JsonConvert.DeserializeObject<string>(json)!;
        return obj;
    }

    /// <summary>
    /// Replace server body data with what we have
    /// </summary>
    public async Task<List<Bod>?> updateSysBodies(long address, List<Bod> bods)
    {
        Game.log($"RCC.updateSysBodies: {address} - bodies: {bods.Count}");

        var json1 = JsonConvert.SerializeObject(bods);
        var body = new StringContent(json1, Encoding.Default, "application/json");
        var response = await RavenColonial.client.PutAsync($"{svcUri}/api/v2/system/{address}/bodies", body);
        var json2 = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            Game.log($"updateSysBodies '{address}' failed: HTTP:{(int)response.StatusCode}({response.StatusCode}): {json2}");
            return null;
        }

        var newBods = JsonConvert.DeserializeObject<List<Bod>>(json2)!;
        return newBods;
    }

    public async Task<string?> getCmdrByApiKey(string apiKey)
    {
        Game.log($"RCC.getCmdrByApiKey");

        var req = new HttpRequestMessage(HttpMethod.Get, $"{svcUri}/api/cmdr/");
        req.Headers.addIf("rcc-key", apiKey);

        var response = await RavenColonial.client.SendAsync(req);
        var json = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
        {
            Game.log($"RCC.getCmdrByApiKey: failed:\n\t{json}");
            return null;
        }

        var data = JsonConvert.DeserializeObject<Dictionary<string, string>>(json)!;
        return data.GetValueOrDefault("displayName");
    }

    public async Task publishCurrentShip(string fid, CmdrCurrentShip ship)
    {
        Game.log(ship.cargo.formatWithHeader($"RCC.publishCurrentShip: {ship.name} ({ship.type})"));

        var json1 = JsonConvert.SerializeObject(ship);
        var body = new StringContent(json1, Encoding.Default, "application/json");
        body.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.PostAsync($"{svcUri}/api/cmdr/currentShip", body);
        var json2 = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
            Game.log($"RCC.publishCurrentShip: HTTP:{(int)response.StatusCode}({response.StatusCode}): failed: {json2}");
    }

    public async Task<List<CmdrShip>?> getShipCargo(string fid, string[] buildIDs)
    {
        Game.log($"RCC.getShipCargo: {string.Join(", ", buildIDs)}");

        var json1 = JsonConvert.SerializeObject(buildIDs);
        var body = new StringContent(json1, Encoding.Default, "application/json");
        body.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.PostAsync($"{svcUri}/api/project/ships", body);
        var json2 = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            Game.log($"getShipCargo: failed: HTTP:{(int)response.StatusCode}({response.StatusCode}): {json2}");
            return null;
        }

        var data = JsonConvert.DeserializeObject<List<CmdrShip>>(json2);
        return data;
    }

    public async Task uploadGGG(string cmdr, string tag, double[] starPos, string json)
    {
        var json1 = JsonConvert.SerializeObject(new JObject()
        {
            { "cmdr", cmdr },
            { "tag", tag },
            { "starPos", new JArray(starPos) },
            { "json", json }
        });
        var body = new StringContent(json1, Encoding.Default, "application/json");

        var response = await RavenColonial.client.PutAsync($"{svcUri}/api/ggg/create", body);
        var json2 = await response.Content.ReadAsStringAsync();

        Game.log($"RCC.uploadGGG: HTTP:{(int)response.StatusCode}({response.StatusCode}) {response.ReasonPhrase}\r\n{json2}");
    }

    public async Task<string> publishQuest(string fid, DefQuest quest)
    {
        // stamp with the platform version of this build
        quest.platformVersion = DefQuest.currentPlatformVersion;

        var json1 = JsonConvert.SerializeObject(quest);
        var body = new StringContent(json1, Encoding.Default, "application/json");
        body.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.PostAsync($"{svcUri}/api/quest/publish", body);
        var json2 = await response.Content.ReadAsStringAsync();

        Game.log($"RCC.publishQuest: HTTP:{(int)response.StatusCode}({response.StatusCode}) {response.ReasonPhrase}");
        if (!response.IsSuccessStatusCode)
        {
            Game.log($"RCC.publishQuest: {json2}");
            Debugger.Break();
            return $"{response.ReasonPhrase}: {json2}";
        }

        return response.ReasonPhrase ?? "?";
    }

    /// <summary> Returns which of the given asset hashes are not yet stored on the server, or null if the request failed </summary>
    public async Task<string[]?> getMissingQuestAssets(string fid, string publisher, string id, IEnumerable<string> hashes)
    {
        var body = new StringContent(JsonConvert.SerializeObject(hashes), Encoding.UTF8, "application/json");
        body.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.PostAsync($"{svcUri}/api/quest/{Uri.EscapeDataString(publisher)}/{Uri.EscapeDataString(id)}/assets/missing", body);
        var json = await response.Content.ReadAsStringAsync();
        Game.log($"RCC.getMissingQuestAssets: HTTP:{(int)response.StatusCode}({response.StatusCode}) {response.ReasonPhrase}");
        if (!response.IsSuccessStatusCode)
        {
            Game.log($"RCC.getMissingQuestAssets: {json}");
            return null;
        }

        return JsonConvert.DeserializeObject<string[]>(json);
    }

    /// <summary> Uploads an asset's raw bytes. Returns null on success, otherwise an error message </summary>
    public async Task<string?> uploadQuestAsset(string fid, string publisher, string id, string hash, byte[] bytes)
    {
        var body = new ByteArrayContent(bytes);
        body.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        body.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.PutAsync($"{svcUri}/api/quest/{Uri.EscapeDataString(publisher)}/{Uri.EscapeDataString(id)}/asset/{Uri.EscapeDataString(hash)}", body);
        Game.log($"RCC.uploadQuestAsset: HTTP:{(int)response.StatusCode}({response.StatusCode}) {response.ReasonPhrase}");
        if (response.IsSuccessStatusCode) return null;

        var txt = await response.Content.ReadAsStringAsync();
        Game.log($"RCC.uploadQuestAsset: {txt}");
        return $"{response.ReasonPhrase}: {txt}";
    }

    public async Task<List<DefQuest>> getPublishedQuests(string fid)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"{svcUri}/api/quest/published");
        req.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.SendAsync(req);
        Game.log($"RCC.getPublishedQuests: HTTP:{(int)response.StatusCode}({response.StatusCode}) {response.ReasonPhrase}");
        if (!response.IsSuccessStatusCode) Debugger.Break();

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return [];
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) return [];

        var json = await response.Content.ReadAsStringAsync();
        var obj = JsonConvert.DeserializeObject<List<DefQuest>>(json) ?? [];

        // hide quests needing a newer build (the server should do this already)
        return obj.Where(q => q.isSupported).ToList();
    }

    public async Task<DefQuest> getQuest(string fid, string publisher, string id, double ver)
    {
        Game.log($"RCC.getQuest: {publisher} / {id} / {ver}");

        var req = new HttpRequestMessage(HttpMethod.Get, $"{svcUri}/api/quest/{Uri.EscapeDataString(publisher)}/{Uri.EscapeDataString(id)}/{ver}/");
        req.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.SendAsync(req);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null!;

        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new Exception(json);

        var obj = JsonConvert.DeserializeObject<DefQuest>(json)!;
        Game.log($"RCC.getQuest: HTTP:{(int)response.StatusCode}({response.StatusCode}) {response.ReasonPhrase}");
        if (!response.IsSuccessStatusCode) Debugger.Break();

        return obj;
    }

    public async Task saveCmdrQuest(string fid, PlayQuest pq)
    {
        if (pq.dev || string.IsNullOrEmpty(pq.publisher) || string.IsNullOrWhiteSpace(pq.id) || pq.ver == 0) return;

        Game.log($"RCC.saveCmdrQuest: {pq.publisher}/{pq.id}/{pq.ver}");

        var json1 = JsonConvert.SerializeObject(pq);
        var body = new StringContent(json1, Encoding.Default, "application/json");
        body.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.PostAsync($"{svcUri}/api/quest/cmdr/save/{Uri.EscapeDataString(pq.publisher)}/{Uri.EscapeDataString(pq.id)}", body);
        //var json2 = await response.Content.ReadAsStringAsync();

        Game.log($"RCC.saveCmdrQuest: HTTP:{(int)response.StatusCode}({response.StatusCode}) {response.ReasonPhrase}");
        if (!response.IsSuccessStatusCode) Debugger.Break();
    }

    public async Task<PlayQuest[]> loadCmdrQuests(string fid, QuestState state)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{svcUri}/api/quest/cmdr/load/{state}");
        req.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.SendAsync(req);
        Game.log($"RCC.loadCmdrQuests: HTTP:{(int)response.StatusCode}({response.StatusCode}) {response.ReasonPhrase}");
        if (!response.IsSuccessStatusCode) Debugger.Break();

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return [];
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) return [];

        var json = await response.Content.ReadAsStringAsync();
        var obj = JsonConvert.DeserializeObject<PlayQQuest[]>(json);
        return obj ?? [];
    }

    public async Task<List<QuestCmdrStatus>> getCmdrQuests(string fid)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"{svcUri}/api/quest/cmdr"); // not including state in path, but we could
        req.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.SendAsync(req);
        Game.log($"RCC.getCmdrQuests: HTTP:{(int)response.StatusCode}({response.StatusCode}) {response.ReasonPhrase}");
        if (!response.IsSuccessStatusCode) Debugger.Break();

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return [];
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) return [];

        var json = await response.Content.ReadAsStringAsync();
        var obj = JsonConvert.DeserializeObject<List<QuestCmdrStatus>>(json) ?? [];
        return obj;
    }

    public async Task<DefQuest> activateQuest(string fid, string publisher, string id)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, $"{svcUri}/api/quest/cmdr/{Uri.EscapeDataString(publisher)}/{Uri.EscapeDataString(id)}");
        req.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.SendAsync(req);
        Game.log($"RCC.activateQuest: HTTP:{(int)response.StatusCode}({response.StatusCode}) {response.ReasonPhrase}");
        if (!response.IsSuccessStatusCode) Debugger.Break();

        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new Exception(json);

        var obj = JsonConvert.DeserializeObject<DefQuest>(json)!;
        return obj;
    }

    public async Task<bool> deleteQuest(string fid, string publisher, string id)
    {
        var req = new HttpRequestMessage(HttpMethod.Delete, $"{svcUri}/api/quest/cmdr/{Uri.EscapeDataString(publisher)}/{Uri.EscapeDataString(id)}");
        req.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.SendAsync(req);
        Game.log($"RCC.deleteQuest: HTTP:{(int)response.StatusCode}({response.StatusCode}) {response.ReasonPhrase}");
        if (!response.IsSuccessStatusCode) Debugger.Break();
        return response.IsSuccessStatusCode;
    }

    public async Task<bool> setQuestState(string fid, string publisher, string id, QuestState newState)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{svcUri}/api/quest/cmdr/{Uri.EscapeDataString(publisher)}/{Uri.EscapeDataString(id)}/state/{newState}");
        req.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.SendAsync(req);
        Game.log($"RCC.setQuestState: HTTP:{(int)response.StatusCode}({response.StatusCode}) {response.ReasonPhrase}");
        if (!response.IsSuccessStatusCode) Debugger.Break();
        return response.IsSuccessStatusCode;
    }

    public async Task<string?> getQuestChapter(string fid, string publisher, string id, double version, string chapterId)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"{svcUri}/api/quest/{Uri.EscapeDataString(publisher)}/{Uri.EscapeDataString(id)}/{version}/chapter/{Uri.EscapeDataString(chapterId)}");
        req.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.SendAsync(req);
        Game.log($"RCC.getQuestChapter: HTTP:{(int)response.StatusCode}({response.StatusCode}) {response.ReasonPhrase}");
        if (!response.IsSuccessStatusCode) Debugger.Break();

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) return null;

        var text = await response.Content.ReadAsStringAsync();
        return text;
    }

    public async Task<byte[]?> getQuestAsset(string fid, string publisher, string id, string hash)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"{svcUri}/api/quest/{Uri.EscapeDataString(publisher)}/{Uri.EscapeDataString(id)}/asset/{Uri.EscapeDataString(hash)}");
        req.Headers.addIf("rcc-key", this.getApiKey(fid));

        var response = await RavenColonial.client.SendAsync(req);
        Game.log($"RCC.getQuestAsset: HTTP:{(int)response.StatusCode}({response.StatusCode}) {response.ReasonPhrase}");
        if (!response.IsSuccessStatusCode) return null;

        return await response.Content.ReadAsByteArrayAsync();
    }

    public async Task<AtlasRoute?> getAtlasRoute(Guid routeId, int maxTimeSeconds = 60)
    {
        Game.log($"RCC.getAtlasRoute: {routeId}");

        try
        {
            var json = await RavenColonial.client.GetStringAsync($"{svcUri}/api/misc/atlas/{routeId.ToString().ToLowerInvariant()}");
            var route = JsonConvert.DeserializeObject<AtlasRoute>(json);
            return route;
        }
        catch (Exception ex)
        {
            Util.isFirewallProblem(ex);
            return null;
        }
    }
}

class AllColonizationCosts : Dictionary<string, Dictionary<string, int>> { }

public class ColonyCost2
{
    public string buildType;
    public string category;
    public int tier;
    public string location;
    public string displayName;
    public List<string> layouts;
    public List<string> alternates = new();
    public Dictionary<string, int> cargo;

    public override string ToString()
    {
        // Used by ComboBox's
        return $"Tier {tier}: {displayName} ({string.Join(", ", layouts)})";
    }

    public static readonly ReadOnlyCollection<ColonyCost2> allCosts = new(Game.rcc.loadDefaultCosts());
}

public class ProjectCore
{
    // Schema.Project
    public string buildType;
    public string buildName;

    public long marketId;
    public long systemAddress;
    public string systemName;
    public double[] starPos;
    public int? bodyNum;
    public string? bodyName;

    public string? factionName;
    public string? architectName;
    public int maxNeed;
    public string? discordLink;
    //public DateTimeOffset? timeDue;
    public bool isPrimaryPort;

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)]
    public Dictionary<string, HashSet<string>> commanders = new();

    // Schema.ProjectNotes
    public string? notes;
}

public class ProjectCreate : ProjectCore
{
    /// <summary>
    /// The ID of the site from /api/v2/system that this project is replacing
    /// </summary>
    public string? systemSiteId;

    // Schema.ProjectCommodity
    public Dictionary<string, int> commodities;
    public ColonisationConstructionDepot? colonisationConstructionDepot;
}

public class Project : ProjectCore
{
    public static string fc_loading = "fc_loading";

    public DateTimeOffset? Timestamp { get; set; }
    public string ETag { get; set; }

    public string buildId;

    public int sumNeed;
    public int sumTotal;
    public bool complete;

    // Schema.ProjectCommodity
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)]
    public Dictionary<string, int> commodities = new();

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)]
    public HashSet<string> ready;

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)]
    public List<ProjectFC> linkedFC;

    public override string ToString()
    {
        // Used as display name by ComboBox
        return $"{systemName}: {buildName}";
    }
}

public class ProjectFC
{
    public long marketId;
    public string name;
    public string displayName;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)]
    public string? systemName;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)]
    public long id64;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)]
    public HashSet<string> assign = new();
}

public class ProjectRef
{
    // Schema.Project
    public required string buildId;
    public required string buildType;
    public required string buildName;

    public long marketId;
    public long systemAddress;
    public required string systemName;
    public required double[] starPos;
    public int? bodyNum;
    public string? bodyName;

    public string? factionName;
    public string? architectName;
}

public class CmdrSummary
{
    public string? primaryBuildId;
    public List<Project> projects;
}

public class ProjectUpdate
{
    [SetsRequiredMembers]
    public ProjectUpdate(string buildId)
    {
        this.buildId = buildId;
    }

    public DateTimeOffset? Timestamp { get; set; }
    public string ETag { get; set; }

    public required string buildId;

    public string? buildType;
    public string? buildName;

    public int? bodyNum;
    public string? bodyName;

    public string? factionName;
    public string? architectName;

    public string? notes;

    public int? maxNeed;
    public Dictionary<string, int>? commodities;
    public ColonisationConstructionDepot? colonisationConstructionDepot;
}

public class FleetCarrier
{
    public long marketId;
    public string name;
    public string displayName;
    public Dictionary<string, int> cargo;

    public override string ToString()
    {
        return $"{displayName} - {name} ({marketId})";
    }
}

public class DataRCC
{
    public int v;
    public long id64;
    public string name;
    public string architect;
    public bool open;
    public int rev;
    public string reserveLevel;
    public List<SystemSite> sites;
    public List<Bod> bodies;
}

public class SystemSite
{
    public string id;
    public string name;
    public int bodyNum;
    public string? buildType;
    public string? buildId;
    public long? marketId;
    public Status status;

    [JsonConverter(typeof(StringEnumConverter))]
    public enum Status
    {
        plan,
        build,
        complete,
        demolish,
    }

    public override string ToString()
    {
        return $"{name} ({buildType}, {id}, {bodyNum})";
    }
}

/// <summary>Represents a body in a system</summary>
public class Bod
{
    public required string name;
    public required int num;
    public required double distLS;
    public required List<int> parents;
    public required BodyType type;
    /// <summary>Need to match Spansh</summary>
    public string? subType;
    public required HashSet<BodyFeature> features;
    public double radius = -1;
    public double temp = -1;
    public double gravity = -1;

    [JsonConverter(typeof(StringEnumConverter))]
    public enum BodyType
    {
        /// <summary>unknown</summary>
        un,
        /// <summary>Black Hole</summary>
        bh,
        /// <summary>Neutron Star</summary>
        ns,
        /// <summary>White Dwarf</summary>
        wd,
        /// <summary>some kind of star</summary>
        st,
        /// <summary>Ammonia World</summary>
        aw,
        /// <summary>Earth Like Body</summary>
        elw,
        /// <summary>Gas Giant</summary>
        gg,
        /// <summary>High Metal Content Body</summary>
        hmc,
        /// <summary>Icy Body</summary>
        ib,
        /// <summary>Metal Rich Body</summary>
        mrb,
        /// <summary>Rock Body</summary>
        rb,
        /// <summary>Rocky Ice Body</summary>
        ri,
        /// <summary>Water Giant</summary>
        wg,
        /// <summary>Water World</summary>
        ww,
        /// <summary>Asteroid cluster</summary>
        ac,
        /// <summary>barycenter</summary>
        bc,
    }

    public static Dictionary<string, BodyType> mapBodyTypeFromPlanetClass = new()
    {
        { "Ammonia world", BodyType.aw },
        { "Earthlike body", BodyType.elw },
        // Gas Giants - BodyType.gg - handled in code
        { "High metal content body", BodyType.hmc },
        { "Icy body", BodyType.ib },
        { "Metal rich body", BodyType.mrb },
        { "Rocky body", BodyType.rb },
        { "Rocky ice body", BodyType.ri },
        { "Water giant", BodyType.wg },
        { "Water world", BodyType.ww },
    };
}

[JsonConverter(typeof(StringEnumConverter))]
public enum BodyFeature
{
    bio,
    geo,
    rings,
    volcanism,
    terraformable,
    tidal,
    landable,
    atmosphere,
}

public class SitesPut
{
    public List<SystemSite> update = new();
    public List<string> delete = new();

    // Intentionally missing: orderIDs
    public string? architect;
    public bool? open;
    public ReserveLevel? reserveLevel;
    // Intentionally missing: snapshot;
    // Intentionally missing: slots;
}

[JsonConverter(typeof(StringEnumConverter))]
public enum ReserveLevel
{
    depleted,
    low,
    common,
    major,
    pristine,
}

public class CmdrCurrentShip
{
    public required string cmdr;
    public required string name; // or ident
    public required string type;
    public required int maxCargo;
    public required Dictionary<string, int> cargo;
}

/// <summary> A brief summary of a published quest </summary>
public class QuestSummary
{
    public required string id;
    public required double ver;
    public required string publisher;
    public required string title;
    public string? desc;
    public QuestState state;
}

/// <summary> A brief summary of a Cmdr's status on a specific quest </summary>
public class QuestCmdrStatus
{
    public required string id;
    public required double ver;
    public required string publisher;

    public QuestState state;
    public DateTimeOffset stateChangedOn;
    /// <summary> The quest platform version of the quest, see DefQuest.platformVersion </summary>
    public int platformVersion;
}

[JsonConverter(typeof(StringEnumConverter))]
public enum QuestState
{
    unknown,
    active,
    paused,
    complete,
    failed,
}

public class PlayQQuest : PlayQuest
{
    public new DefQuest quest
    {
        get => base.quest;
        set => base.quest = value;

    }
}

internal class AtlasRoute
{
    public Result data;
    public string type;

    public class Result
    {
        public bool _fuel_requested;
        public double _range;
        public string _supercharge_type;
        // corridor_ly ?
        public string destination;
        public long elapsed_ms;
        public string method;
        public bool optimised;
        public bool proven_optimal;

        public long slab_half_height_ly;
        public string source;
        public int totalJumps;
        public double total_distance_ly;
        public List<Jump> route;

        public class Jump
        {
            public StarPos coords;
            public double distance_from_start;
            public double distance_to_destination;
            public double? fuel_scooped;
            // TODO: Add more fuel members?
            public long id64;
            public bool is_neutron;
            public double jump_distance;
            public string system;
            public bool used_neutron_boost;
        }
    }
}

public class PatchFC
{
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)]
    public string? name;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)]
    public MarketOrder[] buying;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)]
    public MarketOrder[] selling;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)]
    public string? systemName;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)] 
    public long? id64;

    public class MarketOrder
    {
        public required string name;
        public required int price;
        public int total;
        public int outstanding;
    }
}

public class CmdrShip
{
    public required string cmdr;
    public required string name; // or ident
    public required string type;
    public DateTimeOffset? time;
    public required int maxCargo;
    public required Dictionary<string, int> cargo;
}