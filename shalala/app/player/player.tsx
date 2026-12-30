"use client";
import { useEffect, useRef, useState } from "react";
import Link from "next/link";
import {
  ArrowDown,
  ArrowUp,
  ChevronLeft,
  Disc3,
  FolderOpen,
  Heart,
  Home,
  LibraryBig,
  ListMusic,
  Play,
  Search,
  UserRound,
  X,
  AudioLines,
  Radio,
  Compass,
} from "lucide-react";
import { usePlayback } from "../playback";
import { useListener } from "../music/account/useListener";
import type { Entry } from "../music/account/api";
import { CatalogArtwork } from "../music/catalog-artwork";
import Transport from "./transport";
import "./player.css";

type Data = { artists?: Entry[]; albums?: Entry[]; tracks?: Entry[] };
type View = {
  title: string;
  kind:
    | "artists"
    | "albums"
    | "home"
    | "queue"
    | "saved"
    | "likes"
    | "mix"
    | "discovery"
    | "familiar";
  id?: number;
};
const start: View = { kind: "home", title: "Главная" };
const lists = [
  { kind: "likes", title: "Избранное", icon: Heart },
  { kind: "saved", title: "Моя фонотека", icon: LibraryBig },
  { kind: "mix", title: "Для вас", icon: AudioLines },
  { kind: "discovery", title: "Открытия", icon: Compass },
  { kind: "familiar", title: "Знакомые артисты", icon: Radio },
  { kind: "queue", title: "Очередь", icon: ListMusic },
] as const;
const credit = (t: Entry) => t.artists?.map((a) => a.name).join(", ");
const title = (t: Entry) => [credit(t), t.name].filter(Boolean).join(" — ");
function Art({ item, kind }: { item: Entry; kind: "artists" | "albums" }) {
  const seed = item.id % 17;
  return (
    <i
      className={"bp-art " + kind}
      style={{ "--h": (item.id * 137.5) % 360 } as React.CSSProperties}
    >
      <svg viewBox="0 0 200 200" aria-hidden="true">
        {seed % 3 === 0 ? (
          <g transform="translate(100 100)">
            {Array.from({ length: 38 }, (_, n) => (
              <rect
                key={n}
                transform={`rotate(${n * 4})`}
                x={-150 + n * 4}
                y={-150 + n * 4}
                width={300 - 8 * n}
                height={300 - 8 * n}
                fill={`hsl(${seed * 35 + n * 2} 70% ${32 + (n % 6) * 5}%)`}
                stroke="#fffa"
                strokeWidth=".8"
              />
            ))}
          </g>
        ) : seed % 3 === 1 ? (
          <g>
            {Array.from({ length: 34 }, (_, n) => (
              <circle
                key={n}
                cx={100 + Math.round(Math.sin(n * 0.13) * 38)}
                cy={105 + Math.round(Math.cos(n * 0.16) * 36)}
                r={201 - n * 6}
                fill={`hsl(${seed * 40 + n * 2} 85% ${18 + n * 1.7}%)`}
                stroke="#fff9"
                strokeWidth={n % 4 === 0 ? 2 : 0.5}
              />
            ))}
          </g>
        ) : (
          <>
            <circle
              cx={50 + seed * 6}
              cy={54 + seed * 2}
              r={32 + seed}
              fill="#fff5c9"
            />
            {Array.from({ length: 44 }, (_, n) => {
              const y = 70 + n * 3.6;
              return (
                <path
                  key={n}
                  d={`M-8 ${Math.round(y + 28 * Math.sin(n * 0.08 + seed))} Q45 ${Math.round(y - 75 * Math.cos(seed + n * 0.06))} 100 ${Math.round(y + 18 * Math.sin(n * 0.14))} T210 ${Math.round(y - 38 * Math.cos(seed + n * 0.07))} V260 H-8Z`}
                  fill={`hsl(${seed * 21 + n} 68% ${45 - n * 0.87}%)`}
                  stroke="#fff9"
                  strokeWidth=".65"
                />
              );
            })}
          </>
        )}{" "}
      </svg>
      <CatalogArtwork kind={kind} id={item.id} />
    </i>
  );
}
export default function Player({ home }: { home: Data | null }) {
  const {
    deck: d,
    saved,
    listen,
    playRadio,
    hasCatalogFile,
    activeCatalog,
  } = usePlayback();
  const { state, error, pending, submit } = useListener("picks"),
    user = state?.user;
  const [view, set] = useState<View>(start),
    [q, query] = useState(""),
    [data, result] = useState<Data>(),
    [problem, warn] = useState("");
  const [ids, allow] = useState<number[]>([]);
  const file = useRef<HTMLInputElement>(null),
    search = useRef<HTMLInputElement>(null),
    body = useRef<HTMLDivElement>(null);
  const kind = view.kind,
    term = q.trim(),
    remote = !!(term || view.id);
  const list =
    kind === "mix" || kind === "discovery" || kind === "familiar"
      ? user?.picks?.[kind]?.map((p) => p.item)
      : kind === "likes"
        ? user?.favorites.flatMap((f) =>
            f.kind === "track" && f.item ? [f.item] : [],
          )
        : undefined;
  const tracks = remote ? data?.tracks : list;
  const keys = tracks?.map((t) => t.id).join(",");
  useEffect(() => {
    const cancel = new AbortController();
    allow([]);
    if (!keys) return;
    const all = keys.split(",");
    async function check() {
      try {
        for (let i = 0; i < all.length; i += 80) {
          const response = await fetch(
            "/api/v1/audio/availability?ids=" + all.slice(i, i + 80).join(","),
            { signal: cancel.signal },
          );
          if (!response.ok) throw Error();
          const part = await response.json();
          if (!cancel.signal.aborted) allow((old) => old.concat(part.ids));
        }
      } catch {
        if (!cancel.signal.aborted)
          warn("Не удалось проверить доступность аудио.");
      }
    }
    void check();
    return () => cancel.abort();
  }, [keys]);
  useEffect(() => {
    body.current?.scrollTo(0, 0);
    warn("");
    result(undefined);
    if (!remote) return;
    const control = new AbortController();
    const timer = setTimeout(
      async () => {
        try {
          const r = await fetch(
            "/player/catalog?" +
              (term
                ? "q=" + encodeURIComponent(term)
                : "kind=" + kind + "&id=" + view.id),
            { signal: control.signal },
          );
          if (!r.ok) throw Error();
          const value = await r.json();
          if (!control.signal.aborted) result(value);
        } catch {
          if (!control.signal.aborted) warn("Каталог временно недоступен.");
        }
      },
      term ? 240 : 0,
    );
    return () => {
      clearTimeout(timer);
      control.abort();
    };
  }, [term, view, kind, remote]);
  useEffect(() => {
    function key(e: KeyboardEvent) {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "k") {
        e.preventDefault();
        search.current?.focus();
      }
    }
    window.addEventListener("keydown", key);
    return () => window.removeEventListener("keydown", key);
  }, []);
  function go(v: View) {
    set(v);
    query("");
    result(undefined);
  }
  const open = () => file.current?.click();
  const queue = () => go(lists[5]);
  function cards(group: "albums" | "artists", items?: Entry[]) {
    if (!items?.length) return null;
    return (
      <>
        <h2>{group === "albums" ? "Альбомы" : "Исполнители"}</h2>
        <div className="bp-grid">
          {items.map((a) => (
            <button
              key={a.id}
              onClick={() => go({ kind: group, id: a.id, title: a.name })}
            >
              <Art kind={group} item={a} />
              <b>{a.name}</b>
              <small>{credit(a) || a.country || a.year}</small>
            </button>
          ))}
        </div>
      </>
    );
  }
  const playable =
    tracks?.filter((t) => ids.includes(t.id) || hasCatalogFile(t.id)) || [];
  function play(i: number) {
    playRadio(
      [...playable.slice(i), ...playable.slice(0, i)].map((t) => ({
        id: t.id,
        name: title(t),
        available: ids.includes(t.id),
      })),
    );
  }
  const main = !term && kind === "home",
    queued = !term && kind === "queue";
  const rows = queued ? d.files : saved;
  return (
    <div className="bp">
      <input
        hidden
        ref={file}
        type="file"
        accept="audio/*,.flac,.m4a,.ogg"
        multiple
        onChange={(e) => {
          const files = Array.from(e.target.files || []);
          if (files.length) {
            d.open(files);
            queue();
          }
          e.target.value = "";
        }}
      />
      <div className="bp-side">
        <Link className="bp-logo" href="/music">
          <AudioLines /> Shalala
        </Link>
        <button aria-current={main} onClick={() => go(start)}>
          <Home />
          Главная
        </button>
        <button onClick={open}>
          <FolderOpen />
          Открыть файлы
        </button>
        <h3>
          <LibraryBig /> Моя музыка
        </h3>
        {lists.map(({ icon: Icon, ...v }) => (
          <button
            key={v.kind}
            aria-current={!term && kind === v.kind}
            onClick={() => go(v)}
          >
            <Icon />
            {v.title}
          </button>
        ))}
        <h3>Альбомы</h3>
        {home?.albums?.slice(0, 8).map((a) => (
          <button
            key={a.id}
            onClick={() => go({ kind: "albums", title: a.name, id: a.id })}
          >
            <Disc3 />
            <b>{a.name}</b>
          </button>
        ))}
      </div>
      <div className="bp-body" ref={body}>
        <div className="bp-head">
          {main ? (
            <Link aria-label="Каталог Shalala" href="/music">
              <LibraryBig />
            </Link>
          ) : (
            <button aria-label="На главную" onClick={() => go(start)}>
              <ChevronLeft />
            </button>
          )}
          <label>
            <Search />
            <input
              ref={search}
              placeholder="Поиск музыки"
              value={q}
              maxLength={96}
              onChange={(e) => query(e.target.value)}
            />
            {q ? (
              <button aria-label="Очистить" onClick={() => query("")}>
                <X />
              </button>
            ) : (
              <small>Ctrl K</small>
            )}
          </label>
          <button aria-label="Открыть файлы" onClick={open}>
            <FolderOpen />
          </button>
          <Link aria-label="Профиль" href="/music/account">
            <UserRound />
          </Link>
        </div>
        <h1>{term ? "Поиск" : main ? "Ваша музыка" : view.title}</h1>
        {problem && <p role="alert">{problem}</p>}
        {main ? (
          <>
            <div className="bp-links">
              {lists.map(({ icon: Icon, ...v }) => (
                <button key={v.kind} onClick={() => go(v)}>
                  <i>
                    <Icon />
                  </i>
                  {v.title}
                </button>
              ))}
            </div>
            {!home && (
              <p>
                Каталог временно недоступен. Можно открыть файлы с устройства.
              </p>
            )}
            {cards("albums", home?.albums)}
            {cards("artists", home?.artists)}
          </>
        ) : (
          <>
            {remote && !data && !problem && <p>Ищем музыку…</p>}
            {remote &&
              data &&
              !data.albums?.length &&
              !data.artists?.length &&
              !tracks?.length && <p>Ничего не найдено</p>}
            {!remote && !queued && !user && (
              <p>
                {error ||
                  (!state ? (
                    "Загружаем…"
                  ) : (
                    <>
                      <Link href="/music/account/login">Войдите</Link>, чтобы
                      слушать свою музыку, или{" "}
                      <button onClick={open}>
                        откройте файлы с устройства
                      </button>
                      .
                    </>
                  ))}
              </p>
            )}
            {!remote &&
              user &&
              kind !== "saved" &&
              !queued &&
              !list?.length && (
                <p>Пока нет треков. Добавьте любимую музыку через поиск.</p>
              )}
            {(queued || (!remote && kind === "saved")) && (
              <>
                {!rows.length && (queued || user) && (
                  <button onClick={open}>
                    <FolderOpen />
                    Открыть файлы с устройства
                  </button>
                )}
                {rows.length > 0 && (
                  <button onClick={() => (queued ? d.close() : listen(saved))}>
                    {queued ? "Очистить очередь" : "Слушать всё"}
                  </button>
                )}
                {rows.map((row, i) => (
                  <div className="bp-row" key={row.id}>
                    <button
                      aria-current={queued && i === d.idx}
                      onClick={() =>
                        queued
                          ? d.change(i)
                          : listen([...saved.slice(i), ...saved.slice(0, i)])
                      }
                    >
                      <Play />
                      <b>{row.name}</b>
                    </button>
                    {queued && (
                      <>
                        <button
                          aria-label="Выше"
                          disabled={!i}
                          onClick={() => d.move(i, -1)}
                        >
                          <ArrowUp />
                        </button>
                        <button
                          aria-label="Ниже"
                          disabled={i === rows.length - 1}
                          onClick={() => d.move(i, 1)}
                        >
                          <ArrowDown />
                        </button>
                        <button aria-label="Убрать" onClick={() => d.remove(i)}>
                          <X />
                        </button>
                      </>
                    )}
                  </div>
                ))}
              </>
            )}
            {!!tracks?.length && (
              <>
                <h2>
                  Треки{" "}
                  {playable.length > 0 && (
                    <button className="bp-all" onClick={() => play(0)}>
                      <Play />
                      Слушать · {playable.length}
                    </button>
                  )}
                </h2>
                {tracks.map((t, n) => {
                  const i = playable.findIndex((a) => a.id === t.id),
                    liked = user?.favorites.some(
                      (f) => f.kind === "track" && f.catalog_id === t.id,
                    );
                  return (
                    <div className="bp-row" key={t.id + "-" + n}>
                      <button
                        disabled={i < 0}
                        aria-current={activeCatalog === t.id}
                        onClick={() => play(i)}
                      >
                        {i >= 0 ? <Play /> : n + 1}
                        <b>{title(t)}</b>
                      </button>
                      {user && (
                        <button
                          disabled={pending}
                          aria-label="В избранное"
                          aria-pressed={liked}
                          onClick={() =>
                            submit("favorite", {
                              kind: "track",
                              catalog_id: t.id,
                              liked: !liked,
                            })
                          }
                        >
                          <Heart fill={liked ? "currentColor" : "none"} />
                        </button>
                      )}
                      <Link href={"/music/tracks/" + t.id}>
                        {i < 0 ? "Нет аудио · " : ""}Карточка ↗
                      </Link>
                    </div>
                  );
                })}
                {error && <p role="alert">{error}</p>}
              </>
            )}
            {remote && cards("artists", data?.artists)}
            {remote && cards("albums", data?.albums)}
          </>
        )}
      </div>
      <Transport queue={queue} open={open} expanded={queued} />
    </div>
  );
}
