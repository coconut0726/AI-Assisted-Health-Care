import qrcode from 'qrcode-generator';
import { useMemo } from 'react';
import Svg, { Path } from 'react-native-svg';
import { color } from './theme';

export default function QrCode({ text, size = 210 }: { text: string; size?: number }) {
  const { d, n } = useMemo(() => {
    const qr = qrcode(0, 'M');
    qr.addData(text);
    qr.make();
    const count = qr.getModuleCount();
    let path = '';
    for (let y = 0; y < count; y++) for (let x = 0; x < count; x++) if (qr.isDark(y, x)) path += `M${x} ${y}h1v1h-1z`;
    return { d: path, n: count };
  }, [text]);
  return (
    <Svg width={size} height={size} viewBox={`0 0 ${n} ${n}`} accessibilityLabel="Invite QR code">
      <Path d={d} fill={color.text} />
    </Svg>
  );
}
