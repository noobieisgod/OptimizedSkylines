using OptimizedSkylines.Modules.Diagnostics;

namespace OptimizedSkylines
{
    internal static class Phase12
    {
        private static Trial Current => RuntimeOptions.Current;
        internal static bool Active => Current >= Trial.P12Homes && Current <= Trial.P122Summit || Phase13.Active;
        private static bool City => Current is Trial.P12City or Trial.P121Fusion or Trial.P122Summit;
        private static bool Market => Current is Trial.P121Market or Trial.P121Fusion or Trial.P122Civic;
        private static bool Vision => Current is Trial.P122Vision or Trial.P122Summit;
        private static bool Civic => Current is Trial.P122Civic or Trial.P122Summit;
        internal static bool Homes => Current == Trial.P12Homes || District;
        internal static bool District => Current == Trial.P12District || City;
        internal static bool Routes => Current == Trial.P12Routes || City || Labor || Phase13.Referral;
        internal static bool Events => Current == Trial.P12Events || City;
        internal static bool Frames => Current == Trial.P12Frames || City;
        internal static bool Fields => Current == Trial.P12Fields || City;
        internal static bool Labor => Current == Trial.P121Labor || Market || Reverse || Phase13.Labor;
        internal static bool Receivers => Current == Trial.P121Shadows || Market;
        internal static bool Trade => Current == Trial.P121Trade || Market || Civic || Phase13.Trade;
        internal static bool Remote => Current is Trial.P121Remote or Trial.P121Fusion or Trial.P122Summit;
        internal static bool Occlusion => Current is Trial.P122Occlusion or Trial.P13Survey || Vision;
        internal static bool Atlas => Current == Trial.P122Atlas || Vision || Phase13.Active;
        internal static bool WaterView => Current == Trial.P122Water || Vision || Phase13.Active;
        internal static bool Reverse => Current == Trial.P122Reverse || Civic;
        internal static bool Housing => Current == Trial.P122Housing || Civic;
        internal static bool Leisure => Current == Trial.P122Leisure || Civic;
    }
}
