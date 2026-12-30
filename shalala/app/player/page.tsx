import { read, type Catalog } from "../music/data";
import Player from "./player";
export const metadata = { title: "Плеер · Shalala", robots: { index: false } };
export default async function Page() {
  const home = await read<Catalog>("").catch(() => null);
  return (
    <Player home={home && { albums: home.albums, artists: home.artists }} />
  );
}
