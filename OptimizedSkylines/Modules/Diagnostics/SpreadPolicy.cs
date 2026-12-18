namespace OptimizedSkylines.Modules.Diagnostics
{
    // Consume active 1x observations only. Never lengthen the result deadline.
    internal struct SpreadPolicy
    {
        private int m_Level, m_Bursts, m_Tight, m_Quiet;
        public int Width => 16 + 8 * m_Level;

        public void Observe(int requests, int slack, bool active)
        {
            if (!active)
            {
                this = default;
                return;
            }
            m_Tight = slack >= 0 && slack < 12 ? m_Tight + 1 : 0;
            m_Quiet = requests == 0 ? m_Quiet + 1 : 0;
            if (m_Tight >= 4 || m_Quiet >= 120)
            {
                if (m_Level > 0) m_Level--;
                m_Bursts = m_Tight = m_Quiet = 0;
            }
            else if (requests >= 150 && m_Tight == 0 && ++m_Bursts >= 2)
            {
                if (m_Level < 2) m_Level++;
                m_Bursts = 0;
            }
        }
    }
}
