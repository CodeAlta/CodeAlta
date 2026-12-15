import { useState, type ComponentProps } from "react";
import { Slider } from "@blueprintjs/core";
import { useElementSize } from "./AppWindow";

/**
 * Blueprint's slider in an element of the class given. The slider measures its track once, when it is mounted, and a
 * slider mounted before its dialog or page has a size read every press as the smallest or the largest value: it is
 * made again when the room it has changes, so it always reads a press on the track it is shown with.
 */
export function MeasuredSlider({ className, ...slider }: ComponentProps<typeof Slider> & { className?: string }) {
  const [room, setRoom] = useState<HTMLDivElement | null>(null);
  const { width } = useElementSize(room);
  return <div ref={setRoom} className={className}>
    <Slider key={width} {...slider} />
  </div>;
}
