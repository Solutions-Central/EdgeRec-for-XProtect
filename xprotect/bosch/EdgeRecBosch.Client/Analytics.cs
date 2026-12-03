using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace EdgeRecBosch.Client
{
    /// <summary>One analytics rule as the camera reports it (ONVIF Analytics: Bosch IVA tasks).</summary>
    public sealed class AnalyticsRule
    {
        public string Name { get; set; } = string.Empty;

        public string Type { get; set; } = string.Empty;

        public bool Armed { get; set; } = true;

        /// <summary>Object classes the rule reacts to (empty: any object).</summary>
        public IReadOnlyList<string> Classes { get; set; } = Array.Empty<string>();

        /// <summary>The rule as the camera sent it, for sending it back changed.</summary>
        public XElement Element { get; set; } = new XElement("Rule");
    }

    /// <summary>ONVIF Analytics (the camera's IVA mode and rules) and ONVIF Imaging (brightness, contrast, saturation).</summary>
    public sealed partial class OnvifClient
    {
        public const string Analytics = "/onvif/analytics_service";
        public const string Imaging = "/onvif/imaging_service";
        private static readonly XNamespace Tan = "http://www.onvif.org/ver20/analytics/wsdl";
        private static readonly XNamespace Tt = "http://www.onvif.org/ver10/schema";
        private const string TanDecl = " xmlns:tan=\"http://www.onvif.org/ver20/analytics/wsdl\"";
        private const string TimgDecl = " xmlns:timg=\"http://www.onvif.org/ver20/imaging/wsdl\"";

        /// <summary>The camera's first analytics configuration (Bosch: one, token "1").</summary>
        public string? FirstAnalyticsConfiguration()
        {
            XElement r = Call(Media2, "<tr2:GetAnalyticsConfigurations/>");
            return r.Elements().Where(e => e.Name.LocalName == "Configurations").Select(e => (string?)e.Attribute("token")).FirstOrDefault(t => !string.IsNullOrEmpty(t));
        }

        /// <summary>The analytics module's parameters (Bosch Viproc: Mode, AnalysisType).</summary>
        public Dictionary<string, string> GetAnalyticsModuleParameters(string configuration)
        {
            XElement r = Call(Analytics, "<tan:GetAnalyticsModules" + TanDecl + "><tan:ConfigurationToken>" + Escape(configuration) + "</tan:ConfigurationToken></tan:GetAnalyticsModules>");
            XElement? module = r.Descendants().FirstOrDefault(e => e.Name.LocalName == "AnalyticsModule");
            return module == null ? new Dictionary<string, string>() : SimpleItems(module);
        }

        public void SetAnalyticsModuleParameters(string configuration, string moduleName, string moduleType, IDictionary<string, string> parameters)
        {
            string items = string.Concat(parameters.Select(p => "<tt:SimpleItem Name=\"" + Escape(p.Key) + "\" Value=\"" + Escape(p.Value) + "\"/>"));
            Call(Analytics, "<tan:ModifyAnalyticsModules" + TanDecl + "><tan:ConfigurationToken>" + Escape(configuration) + "</tan:ConfigurationToken>" +
                            "<tan:AnalyticsModule Name=\"" + Escape(moduleName) + "\" Type=\"" + Escape(moduleType) + "\"><tt:Parameters>" + items +
                            "</tt:Parameters></tan:AnalyticsModule></tan:ModifyAnalyticsModules>");
        }

        public IReadOnlyList<AnalyticsRule> GetRules(string configuration)
        {
            XElement r = Call(Analytics, "<tan:GetRules" + TanDecl + "><tan:ConfigurationToken>" + Escape(configuration) + "</tan:ConfigurationToken></tan:GetRules>");
            var list = new List<AnalyticsRule>();
            foreach (XElement rule in r.Elements().Where(e => e.Name.LocalName == "Rule"))
            {
                Dictionary<string, string> items = SimpleItems(rule);
                list.Add(new AnalyticsRule
                {
                    Name = (string?)rule.Attribute("Name") ?? string.Empty,
                    Type = (string?)rule.Attribute("Type") ?? string.Empty,
                    Armed = !items.TryGetValue("Armed", out string? armed) || !string.Equals(armed, "false", StringComparison.OrdinalIgnoreCase),
                    Classes = items.TryGetValue("ClassFilter", out string? classes) ? classes.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>(),
                    Element = new XElement(rule),
                });
            }

            return list;
        }

        /// <summary>The object classes a rule type accepts in its ClassFilter (empty if the camera does not say).</summary>
        public IReadOnlyList<string> GetRuleClasses(string configuration, string ruleType)
        {
            try
            {
                XElement r = Call(Analytics, "<tan:GetRuleOptions" + TanDecl + "><tan:RuleType>" + Escape(ruleType) + "</tan:RuleType><tan:ConfigurationToken>" +
                                             Escape(configuration) + "</tan:ConfigurationToken></tan:GetRuleOptions>");
                XElement? filter = r.Elements().FirstOrDefault(e => e.Name.LocalName == "RuleOptions" && (string?)e.Attribute("Name") == "ClassFilter");
                string list = filter?.Descendants().FirstOrDefault(e => e.Name.LocalName == "StringList")?.Value ?? string.Empty;
                return list.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            }
            catch (OnvifFaultException)
            {
                return Array.Empty<string>();
            }
        }

        public void CreateRule(string configuration, string ruleXml) =>
            Call(Analytics, "<tan:CreateRules" + TanDecl + "><tan:ConfigurationToken>" + Escape(configuration) + "</tan:ConfigurationToken>" + ruleXml + "</tan:CreateRules>");

        public void ModifyRule(string configuration, string ruleXml) =>
            Call(Analytics, "<tan:ModifyRules" + TanDecl + "><tan:ConfigurationToken>" + Escape(configuration) + "</tan:ConfigurationToken>" + ruleXml + "</tan:ModifyRules>");

        public void DeleteRule(string configuration, string name) =>
            Call(Analytics, "<tan:DeleteRules" + TanDecl + "><tan:ConfigurationToken>" + Escape(configuration) + "</tan:ConfigurationToken><tan:RuleName>" +
                            Escape(name) + "</tan:RuleName></tan:DeleteRules>");

        /// <summary>A rule the camera sent, with Armed set, as XML to send back (prefixes tan/tt, declared in the envelope).</summary>
        public static string RuleXml(AnalyticsRule rule, bool armed)
        {
            var copy = new XElement(rule.Element);
            copy.SetAttributeValue(XNamespace.Xmlns + "tan", Tan.NamespaceName);
            copy.SetAttributeValue(XNamespace.Xmlns + "tt", Tt.NamespaceName);
            XElement parameters = copy.Elements().FirstOrDefault(e => e.Name.LocalName == "Parameters") ?? new XElement(Tt + "Parameters");
            if (parameters.Parent == null) copy.AddFirst(parameters);
            XElement? item = parameters.Elements().FirstOrDefault(e => e.Name.LocalName == "SimpleItem" && (string?)e.Attribute("Name") == "Armed");
            if (item == null) parameters.AddFirst(item = new XElement(Tt + "SimpleItem", new XAttribute("Name", "Armed")));
            item.SetAttributeValue("Value", armed ? "true" : "false");
            return copy.ToString(SaveOptions.DisableFormatting);
        }

        /// <summary>Brightness, ColorSaturation and Contrast (camera scale) for a video source; missing ones are left out.</summary>
        public Dictionary<string, double> GetImaging(string videoSource)
        {
            XElement r = Call(Imaging, "<timg:GetImagingSettings" + TimgDecl + "><timg:VideoSourceToken>" + Escape(videoSource) + "</timg:VideoSourceToken></timg:GetImagingSettings>");
            var values = new Dictionary<string, double>();
            XElement? settings = r.Elements().FirstOrDefault(e => e.Name.LocalName == "ImagingSettings");
            foreach (string name in new[] { "Brightness", "ColorSaturation", "Contrast" })
            {
                XElement? e = settings?.Elements().FirstOrDefault(x => x.Name.LocalName == name);
                if (e != null && double.TryParse(e.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) values[name] = v;
            }

            return values;
        }

        /// <summary>Sets some of Brightness, ColorSaturation, Contrast (camera scale); the camera keeps them.</summary>
        public void SetImaging(string videoSource, IDictionary<string, double> values)
        {
            string body = string.Concat(new[] { "Brightness", "ColorSaturation", "Contrast" }.Where(values.ContainsKey)
                .Select(n => "<tt:" + n + ">" + values[n].ToString("0.##", CultureInfo.InvariantCulture) + "</tt:" + n + ">"));
            Call(Imaging, "<timg:SetImagingSettings" + TimgDecl + "><timg:VideoSourceToken>" + Escape(videoSource) + "</timg:VideoSourceToken><timg:ImagingSettings>" +
                          body + "</timg:ImagingSettings><timg:ForcePersistence>true</timg:ForcePersistence></timg:SetImagingSettings>");
        }

        /// <summary>The first video source token (for imaging).</summary>
        public string? FirstVideoSource()
        {
            XElement r = Call(Media2, "<tr2:GetVideoSourceConfigurations/>");
            return r.Descendants().FirstOrDefault(e => e.Name.LocalName == "SourceToken")?.Value.Trim();
        }

        private static Dictionary<string, string> SimpleItems(XElement e) =>
            e.Descendants().Where(x => x.Name.LocalName == "SimpleItem")
                .GroupBy(x => (string?)x.Attribute("Name") ?? string.Empty)
                .ToDictionary(g => g.Key, g => (string?)g.First().Attribute("Value") ?? string.Empty);
    }
}
