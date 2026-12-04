using System.Globalization;
using System.Xml;

namespace CodeAlta.Plugin.Slides.Export;

/// <summary>
/// Emits OpenXML PresentationML slide transitions (<c>p:transition</c> + <c>mc:AlternateContent</c> <c>p159:morph</c>
/// with <c>p:fade</c> fallback) and click-step build animations (<c>p:timing</c> <c>mainSeq</c>) targeting exact
/// emitted shape IDs. Zero reflection, NativeAOT-compatible.
/// </summary>
internal static class SlidesPptxTimingWriter
{
    private const string NsP = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string NsMc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private const string NsP159 = "http://schemas.microsoft.com/office/powerpoint/2015/09/main";

    /// <summary>Writes <c>&lt;p:transition&gt;</c> (or <c>mc:AlternateContent</c> with <c>p159:morph</c>) on an incoming slide.</summary>
    public static void WriteTransition(XmlWriter w, string? transition)
    {
        var norm = (transition ?? string.Empty).Trim().ToLowerInvariant();
        if (norm is "" or "none") return;

        if (norm == "magic")
        {
            w.WriteStartElement("mc", "AlternateContent", NsMc);
            w.WriteStartElement("mc", "Choice", NsMc);
            w.WriteAttributeString("xmlns", "p159", null, NsP159);
            w.WriteAttributeString("Requires", "p159");
            w.WriteStartElement("p", "transition", NsP);
            w.WriteAttributeString("spd", "med");
            w.WriteStartElement("p159", "morph", NsP159);
            w.WriteAttributeString("option", "byObject");
            w.WriteEndElement(); // p159:morph
            w.WriteEndElement(); // p:transition
            w.WriteEndElement(); // mc:Choice

            w.WriteStartElement("mc", "Fallback", NsMc);
            w.WriteStartElement("p", "transition", NsP);
            w.WriteAttributeString("spd", "med");
            w.WriteStartElement("p", "fade", NsP);
            w.WriteEndElement();
            w.WriteEndElement(); // p:transition
            w.WriteEndElement(); // mc:Fallback
            w.WriteEndElement(); // mc:AlternateContent
            return;
        }

        w.WriteStartElement("p", "transition", NsP);
        w.WriteAttributeString("spd", "med");
        if (norm == "push")
        {
            w.WriteStartElement("p", "push", NsP);
            w.WriteAttributeString("dir", "l");
            w.WriteEndElement();
        }
        else
        {
            w.WriteStartElement("p", "fade", NsP);
            w.WriteEndElement();
        }
        w.WriteEndElement();
    }

    /// <summary>
    /// Writes a schema-valid <c>&lt;p:timing&gt;</c> tree with a <c>mainSeq</c> click sequence grouping emitted shape IDs
    /// by ascending <c>Step</c>.
    /// </summary>
    public static void WriteTiming(XmlWriter w, IReadOnlyList<(int Step, uint ShapeId)> stepShapes)
    {
        if (stepShapes.Count == 0) return;

        var grouped = stepShapes
            .Where(static item => item.Step > 0)
            .GroupBy(static item => item.Step)
            .OrderBy(static g => g.Key)
            .ToList();
        if (grouped.Count == 0) return;

        uint ctnId = 1;

        w.WriteStartElement("p", "timing", NsP);
        w.WriteStartElement("p", "tnLst", NsP);

        // Root tmRoot par
        w.WriteStartElement("p", "par", NsP);
        w.WriteStartElement("p", "cTn", NsP);
        w.WriteAttributeString("id", (ctnId++).ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("dur", "indefinite");
        w.WriteAttributeString("restart", "never");
        w.WriteAttributeString("nodeType", "tmRoot");

        w.WriteStartElement("p", "childTnLst", NsP);

        // mainSeq
        w.WriteStartElement("p", "seq", NsP);
        w.WriteAttributeString("concurrent", "1");
        w.WriteAttributeString("nextAc", "seek");
        w.WriteStartElement("p", "cTn", NsP);
        w.WriteAttributeString("id", (ctnId++).ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("dur", "indefinite");
        w.WriteAttributeString("nodeType", "mainSeq");
        w.WriteStartElement("p", "childTnLst", NsP);

        foreach (var stepGroup in grouped)
        {
            // Click group par
            w.WriteStartElement("p", "par", NsP);
            w.WriteStartElement("p", "cTn", NsP);
            w.WriteAttributeString("id", (ctnId++).ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("fill", "hold");
            w.WriteStartElement("p", "stCondLst", NsP);
            w.WriteStartElement("p", "cond", NsP);
            w.WriteAttributeString("delay", "indefinite");
            w.WriteEndElement();
            w.WriteEndElement(); // stCondLst

            w.WriteStartElement("p", "childTnLst", NsP);
            // Outer step par
            w.WriteStartElement("p", "par", NsP);
            w.WriteStartElement("p", "cTn", NsP);
            w.WriteAttributeString("id", (ctnId++).ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("fill", "hold");
            w.WriteStartElement("p", "stCondLst", NsP);
            w.WriteStartElement("p", "cond", NsP);
            w.WriteAttributeString("delay", "0");
            w.WriteEndElement();
            w.WriteEndElement(); // stCondLst

            w.WriteStartElement("p", "childTnLst", NsP);
            var firstInStep = true;
            foreach (var (_, shapeId) in stepGroup)
            {
                w.WriteStartElement("p", "par", NsP);
                w.WriteStartElement("p", "cTn", NsP);
                w.WriteAttributeString("id", (ctnId++).ToString(CultureInfo.InvariantCulture));
                w.WriteAttributeString("presetID", "1");
                w.WriteAttributeString("presetClass", "entr");
                w.WriteAttributeString("presetSubtype", "0");
                w.WriteAttributeString("fill", "hold");
                w.WriteAttributeString("nodeType", firstInStep ? "clickEffect" : "withEffect");
                firstInStep = false;

                w.WriteStartElement("p", "stCondLst", NsP);
                w.WriteStartElement("p", "cond", NsP);
                w.WriteAttributeString("delay", "0");
                w.WriteEndElement();
                w.WriteEndElement(); // stCondLst

                w.WriteStartElement("p", "childTnLst", NsP);
                w.WriteStartElement("p", "set", NsP);
                w.WriteStartElement("p", "cBhvr", NsP);
                w.WriteStartElement("p", "cTn", NsP);
                w.WriteAttributeString("id", (ctnId++).ToString(CultureInfo.InvariantCulture));
                w.WriteAttributeString("dur", "1");
                w.WriteAttributeString("fill", "hold");
                w.WriteStartElement("p", "stCondLst", NsP);
                w.WriteStartElement("p", "cond", NsP);
                w.WriteAttributeString("delay", "0");
                w.WriteEndElement();
                w.WriteEndElement();
                w.WriteEndElement(); // cTn

                w.WriteStartElement("p", "tgtEl", NsP);
                w.WriteStartElement("p", "spTgt", NsP);
                w.WriteAttributeString("spid", shapeId.ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
                w.WriteEndElement(); // tgtEl

                w.WriteStartElement("p", "attrNameLst", NsP);
                w.WriteElementString("p", "attrName", NsP, "style.visibility");
                w.WriteEndElement(); // attrNameLst
                w.WriteEndElement(); // cBhvr

                w.WriteStartElement("p", "to", NsP);
                w.WriteStartElement("p", "strVal", NsP);
                w.WriteAttributeString("val", "visible");
                w.WriteEndElement();
                w.WriteEndElement(); // to
                w.WriteEndElement(); // p:set
                w.WriteEndElement(); // childTnLst
                w.WriteEndElement(); // cTn
                w.WriteEndElement(); // p:par (shape)
            }

            w.WriteEndElement(); // childTnLst
            w.WriteEndElement(); // cTn
            w.WriteEndElement(); // p:par (outer step)
            w.WriteEndElement(); // childTnLst
            w.WriteEndElement(); // cTn
            w.WriteEndElement(); // p:par (click group)
        }

        w.WriteEndElement(); // childTnLst (mainSeq)
        w.WriteEndElement(); // cTn (mainSeq)

        w.WriteStartElement("p", "prevCondLst", NsP);
        w.WriteStartElement("p", "cond", NsP);
        w.WriteAttributeString("evt", "onPrev");
        w.WriteAttributeString("delay", "0");
        w.WriteStartElement("p", "tgtEl", NsP);
        w.WriteStartElement("p", "sldTgt", NsP);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement(); // prevCondLst

        w.WriteStartElement("p", "nextCondLst", NsP);
        w.WriteStartElement("p", "cond", NsP);
        w.WriteAttributeString("evt", "onNext");
        w.WriteAttributeString("delay", "0");
        w.WriteStartElement("p", "tgtEl", NsP);
        w.WriteStartElement("p", "sldTgt", NsP);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement(); // nextCondLst

        w.WriteEndElement(); // p:seq
        w.WriteEndElement(); // childTnLst (tmRoot)
        w.WriteEndElement(); // cTn (tmRoot)
        w.WriteEndElement(); // p:par (tmRoot)
        w.WriteEndElement(); // p:tnLst
        w.WriteEndElement(); // p:timing
    }
}
