// Logo TeleDisco — mesmo traçado vetorial de App.xaml (infinito + aviãozinho)
export default function Logo({ size = 38, radius }) {
  const r = radius ?? Math.round(size * 0.315);
  return (
    <div className="logo-tile" style={{ width: size, height: size, borderRadius: r }} aria-hidden="true">
      <svg width={size * 0.72} height={size * 0.72} viewBox="0 0 64 64" fill="none">
        <defs>
          <linearGradient id="td-inf" x1="0" y1="0.5" x2="1" y2="0.5">
            <stop offset="0" stopColor="#A78BFA" />
            <stop offset="1" stopColor="#FBBF24" />
          </linearGradient>
        </defs>
        <path
          d="M 18,36 C 12,36 9,31 9,26 C 9,21 13,17 18,17 C 25,17 31,26 32,26.5 C 33,27 39,36 46,36 C 51,36 55,32 55,26.5 C 55,21 51,17 46,17 C 39,17 33,26 32,26.5 C 31,27 25,36 18,36 Z"
          stroke="url(#td-inf)"
          strokeWidth="4.6"
          strokeLinecap="round"
          strokeLinejoin="round"
        />
        <path d="M 41,11 L 57,5 L 51,21 L 47,15 L 41,11 Z" fill="#FBBF24" />
      </svg>
    </div>
  );
}
