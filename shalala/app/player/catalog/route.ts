import { read, type Details, type Selection } from "../../music/data";
export async function GET(req: Request) {
  const params = new URL(req.url).searchParams;
  const kind = params.get("kind"),
    id = params.get("id") || "",
    q = params.get("q")?.trim().slice(0, 96);
  const headers = { "Cache-Control": "private, no-store" };
  try {
    if (q) {
      const { albums, artists, tracks } = await read<Selection>(
        "search/?limit=16&q=" + encodeURIComponent(q),
      );
      return Response.json({ albums, artists, tracks }, { headers });
    }
    if (!/^[1-9]\d{0,15}$/.test(id)) return new Response(null, { status: 400 });
    if (kind === "albums") {
      const { artists, tracks } = await read<Details["albums"]>(
        "albums/" + id + "/",
      );
      return Response.json(
        { tracks: tracks.map(({ id, name }) => ({ id, name, artists })) },
        { headers },
      );
    }
    if (kind === "artists") {
      const { name, albums, tracks } = await read<Details["artists"]>(
        "artists/" + id + "/",
      );
      const artists = [{ id: Number(id), name }];
      return Response.json(
        {
          albums: albums.map((a) => ({ ...a, artists })),
          tracks: tracks?.map(({ id, name }) => ({ id, name, artists })) || [],
        },
        { headers },
      );
    }
    return new Response(null, { status: 400 });
  } catch {
    return Response.json({ error: "catalog" }, { status: 503, headers });
  }
}
