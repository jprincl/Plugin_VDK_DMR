namespace SDRSharp.DMR
{
    // 4FSK slicer: the measured levels of the outer symbols place the decision thresholds at the centre and at
    // +/- 2/3 of the outer level. Dibits: +3 = 01, +1 = 00, -1 = 10, -3 = 11 (TS 102 361-1 table 10.3, TS 102 658 table 14.1).
    public sealed class SymbolLevels
    {
        private float _centre;
        private float _upper;
        private float _lower;
        private float _outer;

        public bool Valid => _outer > 0.0f;

        // high, low: measured levels of the +3 and -3 symbols.
        public void Set(float high, float low)
        {
            _centre = (high + low) * 0.5f;
            _outer = (high - low) * 0.5f;
            var threshold = _outer * (2.0f / 3.0f);
            _upper = _centre + threshold;
            _lower = _centre - threshold;
        }

        public void Clear()
        {
            _outer = 0.0f;
        }

        public void CopyFrom(SymbolLevels source)
        {
            _centre = source._centre;
            _upper = source._upper;
            _lower = source._lower;
            _outer = source._outer;
        }

        public byte Dibit(float x)
        {
            if (x >= _upper)
            {
                return 1;
            }
            if (x >= _centre)
            {
                return 0;
            }
            if (x > _lower)
            {
                return 2;
            }
            return 3;
        }
    }
}
