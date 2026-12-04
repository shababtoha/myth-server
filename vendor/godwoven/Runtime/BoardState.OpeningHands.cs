using System.Collections.Generic;

namespace Godwoven
{
    public sealed partial class BoardState
    {
        private void DealOpeningHand(List<CardRules> pool, List<CardInHandState> hand, List<CardRules> deck)
        {
            // A zero size preserves the full-pool diagnostic modes. The deck stays empty.
            if(openingHandSize==0)
            {
                foreach(var card in pool)hand.Add(new CardInHandState(card));
                return;
            }
            var shuffled=new List<CardRules>(pool);
            for(int i=shuffled.Count-1;i>0;i--)
            {
                int other=openingRandom.Next(i+1);
                var card=shuffled[i];shuffled[i]=shuffled[other];shuffled[other]=card;
            }
            for(int i=0;i<openingHandSize;i++)hand.Add(new CardInHandState(shuffled[i]));
            for(int i=openingHandSize;i<shuffled.Count;i++)deck.Add(shuffled[i]);
        }
    }
}
