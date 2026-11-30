// Dot-matrix maps from Natural Earth land (public domain), as one SVG path
// of zero-length segments each (round caps draw the dots).
//   node tools/mapgen/dots.js NE_DIR OUT.json
//
// NE_DIR holds ne_50m_land.geojson and ne_110m_land.geojson from
// github.com/nvkelso/natural-earth-vector (geojson/). The site's maps,
// site/img/map-sea.svg and map-world.svg, are OUT.json's region and world
// paths drawn with stroke #2a3a5c, round caps, widths 4.4 and 4.2.
const fs = require('fs');
const [dir, out] = process.argv.slice(2);

function load(name) {
  const g = JSON.parse(fs.readFileSync(dir + '/' + name, 'utf8'));
  const polys = [];
  for (const f of g.features) {
    const geom = f.geometry;
    const list = geom.type === 'Polygon' ? [geom.coordinates] : geom.type === 'MultiPolygon' ? geom.coordinates : [];
    for (const rings of list) {
      let x0 = 180, x1 = -180, y0 = 90, y1 = -90;
      for (const [x, y] of rings[0]) { x0 = Math.min(x0, x); x1 = Math.max(x1, x); y0 = Math.min(y0, y); y1 = Math.max(y1, y); }
      polys.push({ rings, x0, x1, y0, y1 });
    }
  }
  return polys;
}

function inside(polys, x, y) {
  for (const p of polys) {
    if (x < p.x0 || x > p.x1 || y < p.y0 || y > p.y1) continue;
    let c = false;
    for (const ring of p.rings) {
      for (let i = 0, j = ring.length - 1; i < ring.length; j = i++) {
        const [xi, yi] = ring[i], [xj, yj] = ring[j];
        if ((yi > y) !== (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) c = !c;
      }
    }
    if (c) return true;
  }
  return false;
}

// map({lon0, lon1, lat0, lat1, step, k}): dots every `step` degrees, rows
// offset by half a step; k pixels per degree of latitude, longitude scaled
// by the cosine of the middle latitude.
function map(polys, o) {
  const cx = Math.cos(((o.lat0 + o.lat1) / 2) * Math.PI / 180) * (o.squash || 1);
  const kx = o.k * cx, ky = o.k;
  const W = Math.round((o.lon1 - o.lon0) * kx), H = Math.round((o.lat1 - o.lat0) * ky);
  const proj = (lon, lat) => [+((lon - o.lon0) * kx).toFixed(1), +((o.lat1 - lat) * ky).toFixed(1)];
  let d = '', n = 0, row = 0;
  for (let lat = o.lat1 - o.step / 2; lat > o.lat0; lat -= o.step, row++) {
    const shift = row % 2 ? o.step / 2 : 0;
    for (let lon = o.lon0 + o.step / 2 + shift; lon < o.lon1; lon += o.step) {
      if (inside(polys, lon, lat)) {
        const [x, y] = proj(lon, lat);
        d += 'M' + x + ' ' + y + 'h0';
        n++;
      }
    }
  }
  return { W, H, d, n, proj };
}

const fine = load('ne_50m_land.geojson'), coarse = load('ne_110m_land.geojson');
const cities = {
  kl: [101.69, 3.14], sg: [103.82, 1.35], hk: [114.17, 22.32],
  tokyo: [139.69, 35.69], mumbai: [72.88, 19.08], frankfurt: [8.68, 50.11],
  ashburn: [-77.49, 39.04], saopaulo: [-46.63, -23.55], sydney: [151.21, -33.87],
};
const region = map(fine, { lon0: 96, lon1: 124, lat0: -3.5, lat1: 25, step: 0.42, k: 20 });
const world = map(coarse, { lon0: -170, lon1: 190, lat0: -56, lat1: 76, step: 2.1, k: 4, squash: 1.25 });
const res = {
  region: { W: region.W, H: region.H, n: region.n, d: region.d, at: {} },
  world: { W: world.W, H: world.H, n: world.n, d: world.d, at: {} },
};
for (const [k, [lon, lat]] of Object.entries(cities)) { res.region.at[k] = region.proj(lon, lat); res.world.at[k] = world.proj(lon, lat); }
fs.writeFileSync(out, JSON.stringify(res));
console.log('region', region.W, 'x', region.H, region.n, 'dots', region.d.length, 'chars;', 'world', world.W, 'x', world.H, world.n, 'dots', world.d.length, 'chars');
console.log(JSON.stringify(res.region.at), JSON.stringify(res.world.at));
