import {
  read,
  type Catalog,
  type Details,
  type Selection,
} from "../../music/data";
import { unstable_rethrow } from "next/navigation";

export async function GET(req: Request) {
  const params = new URL(req.url).searchParams;
  const kind = params.get("kind"),
    id = params.get("id") || "",
    q = params.get("q")?.trim().slice(0, 96);
  const headers = { "Cache-Control": "private, no-store" };
  const page = params.get("page") ?? "1",
    discography = params.get("discography") ?? "1";
  if (![page, discography].every((value) => /^[1-9]\d{0,5}$/.test(value)))
    return new Response(null, { status: 400 });
  try {
    if (q) {
      const { albums, artists, tracks, tags } = await read<Selection>(
        "search/?limit=30&q=" + encodeURIComponent(q),
      );
      return Response.json({ albums, artists, tracks, tags }, { headers });
    }
    if (kind === "home") {
      const letter = Array.from(params.get("letter") || "")[0] || "";
      return Response.json(
        await read<Catalog>("?" + new URLSearchParams({ page, letter })),
        { headers },
      );
    }
    if (!/^[1-9]\d{0,15}$/.test(id)) return new Response(null, { status: 400 });
    if (kind === "albums") {
      const { name, year, artists, tracks } = await read<Details["albums"]>(
        "albums/" + id + "/",
      );
      return Response.json(
        {
          name,
          year,
          artists,
          tracks: tracks.map(({ id, name }) => ({ id, name, artists })),
        },
        { headers },
      );
    }
    if (kind === "artists") {
      const { name, albums, tracks, similar, tags, more, moreAlbums } =
        await read<Details["artists"]>(
          "artists/" + id + "/?" + new URLSearchParams({ page, discography }),
        );
      const artists = [{ id: Number(id), name }];
      return Response.json(
        {
          name,
          similar,
          tags,
          more,
          moreAlbums,
          albums: albums.map((a) => ({ ...a, artists })),
          tracks: tracks?.map(({ id, name }) => ({ id, name, artists })) || [],
        },
        { headers },
      );
    }
    if (kind === "tags" || kind === "tracks") {
      const item = await read<Details["tags"] | Details["tracks"]>(
        kind + "/" + id + "/",
      );
      return Response.json(item, { headers });
    }
    return new Response(null, { status: 400 });
  } catch (error) {
    unstable_rethrow(error);
    return Response.json({ error: "catalog" }, { status: 503, headers });
  }
}
