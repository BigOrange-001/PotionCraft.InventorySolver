using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class HybridAStarSearch
{
    private readonly OneStepCapture.Hit[] _captureHits=new OneStepCapture.Hit[12];
    private void TryCapture(Node node)
    {
        var capture=_options.Capture;
        if(capture==null||_options.Lane==SearchLane.Clearance||node.Cost>=_options.MaxIngredients||node.Pending.Count>0)return;
        var count=capture.Query(node.Position,_captureHits,_options.IngredientFamily,_vortexActive);
        for(var h=0;h<count;h++)
        {
            CheckBudget();var hit=_captureHits[h];var index=-1;
            for(var i=0;i<_profiles.Length;i++)if(_profiles[i].Definition.Id==hit.Id){index=i;break;}
            if(index<0||node.Stock[index]<=0)continue;
            var profile=_profiles[index];
            var grind = (float)Math.Round(hit.Grind * 1000) / 1000;
            if(profile.Definition.IsTeleportation)
                TryCrystalGrind(node,index,profile,grind,_actionResults,false);
            else
            {var moved=ExpandNormalAt(node,index,profile,grind,_actionResults);if(moved!=null)_actionResults.Add(moved);}
        }
    }
}
