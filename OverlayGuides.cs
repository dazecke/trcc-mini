using System;
using System.Collections.Generic;
using System.Drawing;

internal sealed class OverlayGuides
{
    private readonly HashSet<int> xs=new HashSet<int>{0,240,480};
    private readonly HashSet<int> ys=new HashSet<int>{0,427,854};

    internal void Add(Rectangle ink)
    {
        if(ink.IsEmpty)return;
        xs.Add(ink.Left);xs.Add(ink.Right);xs.Add(ink.Left+ink.Width/2);
        ys.Add(ink.Top);ys.Add(ink.Bottom);ys.Add(ink.Top+ink.Height/2);
    }

    internal struct Match
    {
        internal readonly int Line;
        internal readonly double Offset;
        internal Match(int line,double offset){Line=line;Offset=offset;}
    }

    internal Match? Find(bool horizontal,int start,int end,int? anchor,double move,double tolerance,int grid)
    {
        int center=horizontal?240:427;
        int limit=horizontal?480:854;
        Match? best=null;
        // Give the element origin a small central target even when a grid or another edge is nearby.
        if(anchor.HasValue && Math.Abs(center-anchor.Value-move)<=Math.Min(3,tolerance))
            return new Match(center,center-anchor.Value-move);
        var targets=horizontal?xs:ys;
        Search(targets,start+move,tolerance,grid,center,limit,ref best);
        if(end!=start)
        {
            Search(targets,end+move,tolerance,grid,center,limit,ref best);
            Search(targets,(start+end)/2+move,tolerance,grid,center,limit,ref best);
        }
        return best;
    }

    private static void Search(HashSet<int> targets,double position,double tolerance,int grid,int center,int limit,ref Match? best)
    {
        foreach(int target in targets) Consider(target,position,tolerance,center,ref best);
        if(grid<=0)return;
        int nearest=center+(int)Math.Round((position-center)/grid)*grid;
        if(nearest>=0 && nearest<=limit)Consider(nearest,position,tolerance,center,ref best);
    }

    private static void Consider(int target,double position,double tolerance,int center,ref Match? best)
    {
        double offset=target-position, distance=Math.Abs(offset);
        if(distance>tolerance)return;
        if(!best.HasValue || distance<Math.Abs(best.Value.Offset) ||
            (distance==Math.Abs(best.Value.Offset) && (target==center || best.Value.Line!=center && target<best.Value.Line)))
            best=new Match(target,offset);
    }
}
