"use client";
import { useEffect, useState, useRef } from "react";
import {
  AudioLines,
  ListMusic,
  Pause,
  Play,
  Repeat1,
  Shuffle,
  SkipBack,
  SkipForward,
  Volume2,
  VolumeX,
  X,
  FolderOpen,
} from "lucide-react";
import { usePlayback } from "../playback";

const graphs = new WeakMap<
  HTMLAudioElement,
  { ctx: AudioContext; analyser: AnalyserNode }
>();
function Spectrum({ node, exit }: { node: AnalyserNode; exit: () => void }) {
  const ref = useRef<HTMLCanvasElement>(null);
  useEffect(() => {
    const canvas = ref.current!,
      g = canvas.getContext("2d")!;
    const bins = new Uint8Array(node.frequencyBinCount);
    let frame = 0;
    function draw() {
      node.getByteFrequencyData(bins);
      const w = canvas.clientWidth,
        h = canvas.clientHeight;
      if (canvas.width !== w || canvas.height !== h) {
        canvas.width = w;
        canvas.height = h;
      }
      g.resetTransform();
      g.clearRect(0, 0, w, h);
      g.translate(w / 2, h / 2);
      const r = Math.min(w, h) * 0.19;
      for (let i = 0; i < 240; i++) {
        const v =
          bins[Math.floor(Math.pow(Math.abs(i - 120) / 120, 2) * 220)] / 255;
        g.rotate(Math.PI / 120);
        g.fillStyle = "hsl(" + (340 + v * 42) + " 95% " + (46 + v * 38) + "%)";
        g.fillRect(-1, r, 2, 3 + v * r * 1.35);
      }
      frame = requestAnimationFrame(draw);
    }
    draw();
    return () => cancelAnimationFrame(frame);
  }, [node]);
  return (
    <div className="bp-spectrum">
      <canvas ref={ref} />
      <button aria-label="Закрыть визуализацию" onClick={exit}>
        <X />
      </button>
    </div>
  );
}
function clock(t: number) {
  return Math.floor(t / 60) + ":" + String(Math.floor(t % 60)).padStart(2, "0");
}
export default function Transport({
  queue,
  open,
  expanded,
}: {
  queue: () => void;
  open: () => void;
  expanded: boolean;
}) {
  const { deck: d } = usePlayback(),
    item = d.files[d.idx];
  const [time, tick] = useState(0),
    [length, duration] = useState(0),
    [playing, run] = useState(false),
    [volume, level] = useState(1);
  const [visual, show] = useState<AnalyserNode>(),
    [failed, fail] = useState(false);
  const previous = useRef(1);
  useEffect(() => fail(false), [item?.url]);
  useEffect(() => {
    const a = d.audio.current;
    if (!a) {
      run(false);
      tick(0);
      duration(0);
      show(undefined);
      return;
    }
    const sync = () => {
      tick(a.currentTime);
      duration(Number.isFinite(a.duration) ? a.duration : 0);
      run(!a.paused);
      level(a.muted ? 0 : a.volume);
    };
    const events = [
      "timeupdate",
      "play",
      "pause",
      "durationchange",
      "volumechange",
      "emptied",
    ];
    sync();
    events.forEach((e) => a.addEventListener(e, sync));
    return () => events.forEach((e) => a.removeEventListener(e, sync));
  }, [item?.url, d.audio]);
  function toggle() {
    const a = d.audio.current;
    if (!a) return open();
    if (!a.paused) return a.pause();
    fail(false);
    a.play().catch(() => fail(true));
  }
  useEffect(() => {
    function key(e: KeyboardEvent) {
      if (e.key === "Escape") show(undefined);
      if (
        e.code === "Space" &&
        !e.repeat &&
        !(e.target as HTMLElement).closest("input,button,a,textarea")
      ) {
        e.preventDefault();
        toggle();
      }
    }
    window.addEventListener("keydown", key);
    return () => window.removeEventListener("keydown", key);
  });
  function adjust(v: number) {
    const a = d.audio.current;
    if (a) {
      a.muted = false;
      a.volume = v;
      if (v) previous.current = v;
    }
  }
  async function spectrum() {
    const a = d.audio.current;
    if (!a || visual) return show(undefined);
    try {
      let graph = graphs.get(a);
      if (!graph) {
        const ctx = new AudioContext(),
          analyser = ctx.createAnalyser();
        analyser.fftSize = 1024;
        ctx
          .createMediaElementSource(a)
          .connect(analyser)
          .connect(ctx.destination);
        graph = { ctx, analyser };
        graphs.set(a, graph);
      }
      await graph.ctx.resume();
      show(graph.analyser);
    } catch {
      fail(true);
    }
  }
  const Icon = playing ? Pause : item ? Play : FolderOpen;
  const [artist, ...rest] = (item?.name || "").split(" — ");
  return (
    <>
      {visual && <Spectrum node={visual} exit={() => show(undefined)} />}
      <div className="bp-bar">
        <input
          aria-label="Позиция"
          className="bp-range"
          type="range"
          min="0"
          max={length || 1}
          step=".1"
          value={time}
          disabled={!length}
          style={{
            background:
              "linear-gradient(to right,#ff274b " +
              (100 * time) / (length || 1) +
              "%,#ffffff26 0)",
          }}
          onChange={(e) => {
            if (d.audio.current) d.audio.current.currentTime = +e.target.value;
          }}
        />
        <button className="bp-now" onClick={item ? queue : open}>
          <i>
            <AudioLines />
          </i>
          <span>
            <b>{rest.join(" — ") || artist || "Открыть музыку"}</b>
            <small>
              {d.error || failed
                ? "Ошибка воспроизведения"
                : rest.length
                  ? artist
                  : item
                    ? d.idx + 1 + " / " + d.files.length
                    : "Файлы с устройства"}
            </small>
          </span>
        </button>
        <div className="bp-controls">
          <button
            aria-label="Перемешать очередь"
            disabled={d.files.length < 2}
            onClick={d.shuffle}
          >
            <Shuffle />
          </button>
          <button
            aria-label="Предыдущий"
            disabled={!d.idx}
            onClick={() => d.change(d.idx - 1)}
          >
            <SkipBack />
          </button>
          <button
            className="bp-play"
            aria-label={playing ? "Пауза" : item ? "Играть" : "Выбрать файлы"}
            onClick={toggle}
          >
            <Icon />
          </button>
          <button
            aria-label="Следующий"
            disabled={d.idx + 1 >= d.files.length}
            onClick={() => d.change(d.idx + 1)}
          >
            <SkipForward />
          </button>
          <button
            aria-label="Повтор трека"
            disabled={!item}
            aria-pressed={d.repeat}
            onClick={() => d.setRepeat(!d.repeat)}
          >
            <Repeat1 />
          </button>
        </div>
        <div className="bp-tools">
          <small>
            {clock(time)} / {clock(length)}
          </small>
          <button
            aria-label="Визуализация"
            aria-pressed={!!visual}
            disabled={!item}
            onClick={spectrum}
          >
            <AudioLines />
          </button>
          <button
            aria-label="Очередь"
            aria-pressed={expanded}
            onClick={() => {
              show(undefined);
              queue();
            }}
          >
            <ListMusic />
          </button>
          <button
            aria-label="Звук"
            disabled={!item}
            onClick={() => adjust(volume ? 0 : previous.current)}
          >
            {volume ? <Volume2 /> : <VolumeX />}
          </button>
          <input
            aria-label="Громкость"
            disabled={!item}
            type="range"
            min="0"
            max="1"
            step=".01"
            value={volume}
            onChange={(e) => adjust(+e.target.value)}
          />
        </div>
      </div>
    </>
  );
}
