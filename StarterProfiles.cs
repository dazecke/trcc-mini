using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;

internal static class StarterProfiles
{
    internal static bool IsMedium(string key)
    { return key=="@Minimal" || key=="@Balanced" || key=="@Poster"; }

    private static ThemeElement Clock(int x,int y,int size,int format,Color color,int align=1)
    {
        return new ThemeElement{Kind=ElementKind.Clock,Name="Uhrzeit",X=x,Y=y,Align=align,Size=size,
            Format=format,Fill=color,FontName="Segoe UI Light",Bold=false};
    }

    private static ThemeElement Date(int x,int y,int size,int format,Color color,int align=1)
    {
        return new ThemeElement{Kind=ElementKind.Date,Name="Datum",X=x,Y=y,Align=align,Size=size,Format=format,Fill=color,Bold=false};
    }

    private static ThemeElement Meter(int source,int x,int y,int size,int align,Color color)
    {
        return new ThemeElement{Kind=ElementKind.Sensor,Name=source==0?"CPU-Auslastung":"GPU-Auslastung",X=x,Y=y,Align=align,
            Text=source==0?"CPU":"GPU",Size=size,Source=source,Fill=color,Bold=false};
    }

    private static ThemeElement Shape(ElementKind kind,int x,int y,int width,int height,Color color)
    {
        return new ThemeElement{Kind=kind,Name=kind==ElementKind.Ellipse?"Kreis":"Farbfläche",X=x,Y=y,Width=width,Height=height,Fill=color};
    }

    private static Tuple<ProfileState,string> Make(string name,string id,params ThemeElement[] elements)
    {
        int flags=OverlayControl.IntervalOption(10);
        var preferences=new UserPreferences(WindowTheme.System,true,false,flags,OverlayLayout.Default,new ThemeDesign(elements));
        return Tuple.Create(new ProfileState(Guid.Parse(id),"@"+name,preferences,PreparedMedia.DefaultFps,100),name);
    }

    internal static IEnumerable<Tuple<ProfileState,string>> All()
    {
        Color pearl=Color.FromArgb(238,241,246), gray=Color.FromArgb(187,202,224),
            olive=Color.FromArgb(213,218,174), sand=Color.FromArgb(255,218,186);
        yield return Make("Minimal","61a33b21-2af0-4479-9c67-e33ee08c12c1",
            Meter(0,42,55,21,0,gray),Meter(2,438,55,21,2,gray),
            Clock(240,323,112,0,pearl),Date(240,457,30,7,gray));

        yield return Make("Balanced","61a33b21-2af0-4479-9c67-e33ee08c12c2",
            Shape(ElementKind.Rectangle,36,557,408,115,Color.FromArgb(184,77,89,51)),
            Date(240,205,33,6,olive),Clock(240,300,110,1,Color.FromArgb(247,242,222)),
            Meter(0,69,598,30,0,olive),Meter(2,411,598,30,2,olive));

        yield return Make("Poster","61a33b21-2af0-4479-9c67-e33ee08c12c3",
            Shape(ElementKind.Ellipse,208,308,304,304,Color.FromArgb(217,180,83,62)),
            Shape(ElementKind.Rectangle,46,118,36,6,sand),Date(46,150,34,11,sand,0),
            Clock(41,290,109,4,Color.FromArgb(254,236,219),0),Meter(0,46,690,29,0,sand),Meter(2,46,733,29,0,sand));
    }

    internal static Stream Asset(string name)
    {
        var stream=typeof(StarterProfiles).Assembly.GetManifestResourceStream("TRCCMini.Profiles."+name);
        if(stream==null)throw new InvalidDataException("Ein mitgeliefertes Profilbild fehlt.");
        return stream;
    }

    internal static byte[] Backdrop(string key)
    {
        using(var input=Asset(key.Substring(1)+".jpg"))
        using(var output=new MemoryStream())
        { input.CopyTo(output);return output.ToArray(); }
    }
}
