using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace EdgeRec.Shared
{
    /// <summary>
    /// Keeps only the analytics objects EdgeRec records for, so every box XProtect draws (live, in playback, in metadata
    /// search) has video of a person or vehicle behind it. Cameras keep tracking things they cannot classify (typically
    /// as someone leaves the picture or goes behind something), and in playback XProtect drew those over the last
    /// picture before a gap, where the SD card has no video because nobody it records for was there.
    /// Works on the ONVIF MetadataStream that XpMetadata writes (classes as tt:Appearance/tt:Class/tt:Type, normalised:
    /// Human, HumanFace, Vehicle, Bike, LicensePlate, Animal, Other). A frame left without objects is still sent, so
    /// earlier boxes are cleared. Compiled into each EdgeRec driver.
    /// </summary>
    internal static class ObjectFilter
    {
        private static readonly string[] People = { "Human", "HumanFace" };
        private static readonly string[] Vehicles = { "Vehicle", "Bike", "LicensePlate" };

        /// <summary>
        /// The document with only the objects kept for the recording mode ("people_vehicles", "people", "vehicles",
        /// "continuous": any classified object; anything else counts as "people_vehicles"). Unclassified objects never stay.
        /// </summary>
        public static string Filter(string xml, string recordingMode)
        {
            if (string.IsNullOrEmpty(xml) || xml.IndexOf("Object", StringComparison.Ordinal) < 0) return xml;
            XDocument doc;
            try
            {
                doc = XDocument.Parse(xml);
            }
            catch (Exception)
            {
                return xml; // not ours to judge
            }

            List<XElement> objects = doc.Descendants().Where(e => e.Name.LocalName == "Object" && e.Parent?.Name.LocalName == "Frame").ToList();
            bool removed = false;
            foreach (XElement o in objects)
            {
                if (Keep(ClassesOf(o), recordingMode)) continue;
                o.Remove();
                removed = true;
            }

            return removed ? (doc.Declaration?.ToString() ?? string.Empty) + doc.ToString(SaveOptions.DisableFormatting) : xml;
        }

        private static IEnumerable<string> ClassesOf(XElement obj) =>
            obj.Elements().Where(e => e.Name.LocalName == "Appearance")
                .SelectMany(a => a.Elements().Where(e => e.Name.LocalName == "Class"))
                .SelectMany(c => c.Elements().Where(e => e.Name.LocalName == "Type"))
                .Select(t => t.Value.Trim())
                .Where(t => t.Length > 0);

        private static bool Keep(IEnumerable<string> classes, string recordingMode)
        {
            List<string> list = classes.ToList();
            if (list.Count == 0) return false;
            bool people = list.Any(c => People.Contains(c, StringComparer.OrdinalIgnoreCase));
            bool vehicles = list.Any(c => Vehicles.Contains(c, StringComparer.OrdinalIgnoreCase));
            switch (recordingMode)
            {
                case "continuous":
                    return true;
                case "people":
                    return people;
                case "vehicles":
                    return vehicles;
                default:
                    return people || vehicles;
            }
        }
    }
}
