using System.Text;
using System.Text.RegularExpressions;
using Malx_AI;

namespace Axiom.Core.Chat;

/// <summary>
/// The page the Canvas shows. Model-written code runs in it, so it is treated as hostile: a policy that names no
/// network source, and the artifact alone in a sandboxed frame with an opaque origin. The web view adds the engine's
/// own blocking underneath (Axiom.Desktop, CanvasGuard); both have to hold.
/// </summary>
public static class CanvasPage
{
    /// <summary>
    /// What the page may load: only what is already inside it. The frame inherits this from the page around it, and
    /// "frame-src 'none'" also stops the frame from going anywhere else.
    /// </summary>
    public const string Policy =
        "default-src 'none'; script-src 'unsafe-inline' 'unsafe-eval' data: blob:; style-src 'unsafe-inline' data:; "
        + "img-src data: blob:; font-src data: blob:; media-src data: blob:; connect-src data: blob:; worker-src blob: data:; "
        + "frame-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'";

    private const string Head = "<meta charset=\"utf-8\"><meta name=\"referrer\" content=\"no-referrer\">"
        + "<meta http-equiv=\"Content-Security-Policy\" content=\"" + Policy + "\">";

    // In the frame, before anything of the artifact's. None of it is a safety layer except the removal of WebRTC, which
    // repeats what the engine's settings do. Links inside the page scroll, because in a frame "#part" would navigate.
    private const string FrameHelper =
        "<script>(function(){"
        + "['RTCPeerConnection','webkitRTCPeerConnection','RTCDataChannel'].forEach(function(n){try{Object.defineProperty(window,n,{value:undefined,configurable:false});}catch(e){}});"
        + "document.addEventListener('click',function(v){var a=v.target&&v.target.closest&&v.target.closest('a[href^=\"#\"]');if(!a||v.defaultPrevented)return;"
        + "v.preventDefault();var id=a.getAttribute('href').slice(1);var t=id&&(document.getElementById(id)||document.getElementsByName(id)[0]);"
        + "if(t)t.scrollIntoView();else window.scrollTo(0,0);});"
        + "window.addEventListener('message',function(v){if(v.source!==parent||!v.data||v.data.axiom!=='snapshot')return;"
        + "var c=document.documentElement.cloneNode(true),live=document.querySelectorAll('canvas'),copy=c.querySelectorAll('canvas');"
        + "for(var i=0;i<live.length;i++){try{var m=document.createElement('img');m.src=live[i].toDataURL();m.style.cssText=live[i].style.cssText;"
        + "m.width=live[i].clientWidth;m.height=live[i].clientHeight;copy[i].replaceWith(m);}catch(e){}}"
        + "c.querySelectorAll('script,meta[http-equiv],base,iframe').forEach(function(n){n.remove();});"
        + "parent.postMessage({axiom:'snapshot',html:'<html>'+c.innerHTML+'</html>'},'*');});"
        + "})();</script>";

    private const string ProbeReporter =
        "<script>window.addEventListener('load',function(){setTimeout(function(){parent.postMessage({axiom:'probe',json:"
        + ArtifactPreflight.ProbeReadScript + "},'*');},1200);});</script>";

    // Outside the frame: keeps what the frame reports for the app to read. All of it is the artifact's own word.
    private const string HostScript =
        "<script>(function(){var f=document.getElementById('f');window.addEventListener('message',function(v){"
        + "if(v.source!==f.contentWindow||!v.data)return;"
        + "if(v.data.axiom==='probe'&&typeof v.data.json==='string'&&!window.axiomProbe)window.axiomProbe=v.data.json.slice(0,8000);"
        + "if(v.data.axiom==='snapshot'&&typeof v.data.html==='string')window.axiomSnapshot=v.data.html.slice(0,6000000);});})();</script>";

    public const string ReadProbeScript = "window.axiomProbe || ''";
    public const string AskForSnapshotScript =
        "window.axiomSnapshot='';document.getElementById('f').contentWindow.postMessage({axiom:'snapshot'},'*');''";
    public const string ReadSnapshotScript = "window.axiomSnapshot || ''";

    /// <param name="source">The artifact's render source.</param>
    /// <param name="assetFolder">Where Assets/vendor lies.</param>
    /// <param name="probe">Report script errors, sideways scrolling and an empty page.</param>
    public static string Build(string source, string assetFolder, bool probe, string background)
    {
        // three.js pages get an import map when they need one; the files come from Axiom's bundled copy.
        string artifact = CanvasLibraries.Inline(ArtifactLibraries.PrepareHtml(source), assetFolder);
        artifact = NameScripts(artifact);
        if (probe)
            artifact = ArtifactPreflight.InjectProbe(artifact);
        artifact = CanvasLibraries.InsertFirst(artifact, Head + FrameHelper + (probe ? ProbeReporter : string.Empty));
        return "<!DOCTYPE html><html><head>" + Head
            + "<style>html,body{margin:0;height:100%;overflow:hidden;background:" + background + "}iframe{border:0;width:100%;height:100%;display:block}</style></head>"
            + "<body><iframe id=\"f\" title=\"Artifact\" sandbox=\"allow-scripts\" referrerpolicy=\"no-referrer\" srcdoc=\""
            + artifact.Replace("&", "&amp;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal)
            + "\"></iframe>" + HostScript + "</body></html>";
    }

    // Comments and SVG are matched only to be stepped over: an SVG script takes no "src".
    private static readonly Regex Scripts = new(
        @"<!--[\s\S]*?-->|<svg\b[\s\S]*?</svg\s*>|<script\b(?<attributes>(?:[^>""']|""[^""]*""|'[^']*')*)>(?<code>[\s\S]*?)</script\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex OtherKind = new(
        @"\ssrc\s*=|\stype\s*=\s*(?![""']?(?:(?:text|application)/(?:java|ecma)script)?[""']?(?:\s|$))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Deferral = new(@"\s(?:defer|async)(?:\s*=\s*(?:""[^""]*""|'[^']*'|[^\s""'>]+))?(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The page's own classic scripts as data: addresses. In a frame with an opaque origin WebKit reports an error in
    /// an inline script only as "Script error.", which tells neither the page check nor the repair anything; from a
    /// data: address it gives the real message. They still run in the same order and share the same globals.
    /// </summary>
    private static string NameScripts(string html) => Scripts.Replace(html, match =>
    {
        string attributes = match.Groups["attributes"].Value;
        string code = match.Groups["code"].Value;
        if (!match.Groups["code"].Success || code.Trim().Length == 0 || OtherKind.IsMatch(attributes))
            return match.Value;
        return $"<script{Deferral.Replace(attributes, string.Empty)} src=\"data:text/javascript;charset=utf-8;base64,{Convert.ToBase64String(Encoding.UTF8.GetBytes(code))}\"></script>";
    });

    /// <summary>A finished page frozen for printing: what it drew, with nothing left that runs.</summary>
    public static string BuildPrintPage(string snapshot)
    {
        const string policy = "<meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline' data:; "
            + "img-src data: blob:; font-src data: blob:; base-uri 'none'; form-action 'none'\">"
            + "<style>@page{margin:1cm}html{-webkit-print-color-adjust:exact;print-color-adjust:exact;background:#fff}</style>";
        // In front of all of it: the page chose what is in the snapshot, also where a head seems to start.
        return "<!DOCTYPE html><html><head>" + policy + "</head>" + snapshot;
    }
}
