using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using GeoTiffCOG;
using hajk.Data;
using hajk.Models;
using Mapsui.Projections;
using SharpGPX;
using SharpGPX.GPX1_1;
using System.Text.Json;

namespace hajk.Fragments
{
    /// <summary>Displays a saved route or track on locally cached elevation data in an interactive 3D view.</summary>
    public sealed class Fragment_gpx_3d : AndroidX.Fragment.App.Fragment
    {
        private const string RouteIdArgument = "route_id";
        private const int GridSize = 49;
        private Android.Webkit.WebView? _webView;

        public static Fragment_gpx_3d Create(int routeId)
        {
            var fragment = new Fragment_gpx_3d();
            var arguments = new Bundle();
            arguments.PutInt(RouteIdArgument, routeId);
            fragment.Arguments = arguments;
            return fragment;
        }

        public override Android.Views.View? OnCreateView(LayoutInflater? inflater, ViewGroup? container, Bundle? savedInstanceState)
        {
            Android.Views.View? view = inflater?.Inflate(Resource.Layout.fragment_gpx_3d, container, false);
            if (view == null)
            {
                return null;
            }

            _webView = view.FindViewById<Android.Webkit.WebView>(Resource.Id.gpx3dWebView);
            view.FindViewById<Android.Widget.Button>(Resource.Id.buttonExitGpx3d)!.Click += (_, _) => ParentFragmentManager?.PopBackStack();
            _ = LoadRouteAsync(view);
            return view;
        }

        private async Task LoadRouteAsync(Android.Views.View view)
        {
            try
            {
                int routeId = Arguments?.GetInt(RouteIdArgument) ?? 0;
                GPXDataRouteTrack? record = await RouteDatabase.GetRouteTrackAsync(routeId);
                if (record?.GPX == null)
                {
                    ShowError(view, "The route or track could not be loaded");
                    return;
                }

                GpxClass gpx = await Task.Run(() => GpxClass.FromXml(record.GPX));
                var points = GetRoutePoints(gpx);
                if (points.Count < 2)
                {
                    ShowError(view, "The route or track has no usable points");
                    return;
                }

                var (minX, minY, maxX, maxY) = GetBounds(points);
                double padding = Math.Max(100, Math.Max(maxX - minX, maxY - minY) * 0.15);
                minX -= padding;
                minY -= padding;
                maxX += padding;
                maxY += padding;

                var elevationFiles = new Dictionary<string, GeoTiff>(StringComparer.Ordinal);
                try
                {
                    var heights = await Task.Run(() => SampleTerrain(minX, minY, maxX, maxY, elevationFiles));
                    double average = heights.Where(float.IsFinite).DefaultIfEmpty(float.NaN).Average();
                    if (!double.IsFinite(average))
                    {
                        ShowError(view, "No downloaded elevation tiles cover this route. Download its offline elevation data first.");
                        return;
                    }

                    for (int i = 0; i < heights.Length; i++)
                    {
                        if (!float.IsFinite(heights[i]))
                        {
                            heights[i] = (float)average;
                        }
                    }

                    var route = new List<object>(points.Count);
                    foreach (var point in points)
                    {
                        double elevation = await Task.Run(() => ReadLocalElevation(point.Latitude, point.Longitude, elevationFiles)) ?? average;
                        var (x, y) = SphericalMercator.FromLonLat(point.Longitude, point.Latitude);
                        route.Add(new { x = x - (minX + maxX) / 2, z = y - (minY + maxY) / 2, h = elevation });
                    }

                    var poiPoints = new List<object>();
                    if (Preferences.Get("DrawPOIOnGui", Fragment_Preferences.DrawPOIonGui_b))
                    {
                        List<GPXDataPOI> pois = await POIDatabase.GetAllPOIsAsync();
                        foreach (GPXDataPOI poi in pois)
                        {
                            var (poiX, poiY) = SphericalMercator.FromLonLat((double)poi.Lon, (double)poi.Lat);
                            if (poiX < minX || poiX > maxX || poiY < minY || poiY > maxY) continue;
                            double poiElevation = await Task.Run(() => ReadLocalElevation((double)poi.Lat, (double)poi.Lon, elevationFiles)) ?? average;
                            poiPoints.Add(new { x = poiX - (minX + maxX) / 2, z = poiY - (minY + maxY) / 2, h = poiElevation, name = poi.Name ?? string.Empty });
                        }
                    }

                    var data = new
                    {
                        grid = GridSize,
                        minX = minX - (minX + maxX) / 2,
                        minY = minY - (minY + maxY) / 2,
                        maxX = maxX - (minX + maxX) / 2,
                        maxY = maxY - (minY + maxY) / 2,
                        heights,
                        route,
                        pois = poiPoints,
                        color = record.LineColor ?? (record.GPXType == GPXType.Route ? "Blue" : "Red"),
                        name = record.Name ?? string.Empty
                    };

                    string json = JsonSerializer.Serialize(data);
                    string html = ViewerHtml.Replace("__GPX_DATA__", json, StringComparison.Ordinal);
                    if (_webView == null || !IsAdded)
                    {
                        return;
                    }

                    _webView.Settings.JavaScriptEnabled = true;
                    _webView.Settings.DomStorageEnabled = false;
                    _webView.SetBackgroundColor(Android.Graphics.Color.Rgb(225, 235, 242));
                    _webView.SetWebViewClient(new WebViewClient());
                    _webView.LoadDataWithBaseURL("https://appassets.androidplatform.net/", html, "text/html", "UTF-8", null);
                }
                finally
                {
                    foreach (GeoTiff tile in elevationFiles.Values)
                    {
                        tile.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Fragment_gpx_3d - Failed to create 3D view");
                ShowError(view, "Unable to create the 3D view");
            }
        }

        private static List<(double Latitude, double Longitude)> GetRoutePoints(GpxClass gpx)
        {
            var result = new List<(double Latitude, double Longitude)>();
            foreach (rteType route in gpx.Routes)
            {
                result.AddRange(route.rtept.Select(point => ((double)point.lat, (double)point.lon)));
            }

            foreach (trkType track in gpx.Tracks)
            {
                foreach (trksegType segment in track.trkseg)
                {
                    result.AddRange(segment.trkpt.Select(point => ((double)point.lat, (double)point.lon)));
                }
            }

            return result;
        }

        private static (double MinX, double MinY, double MaxX, double MaxY) GetBounds(List<(double Latitude, double Longitude)> points)
        {
            var projected = points.Select(point => SphericalMercator.FromLonLat(point.Longitude, point.Latitude)).ToList();
            return (projected.Min(point => point.Item1), projected.Min(point => point.Item2),
                projected.Max(point => point.Item1), projected.Max(point => point.Item2));
        }

        private static float[] SampleTerrain(double minX, double minY, double maxX, double maxY, Dictionary<string, GeoTiff> openTiles)
        {
            var heights = new float[GridSize * GridSize];
            for (int row = 0; row < GridSize; row++)
            {
                double y = maxY - (maxY - minY) * row / (GridSize - 1);
                for (int column = 0; column < GridSize; column++)
                {
                    double x = minX + (maxX - minX) * column / (GridSize - 1);
                    var (longitude, latitude) = SphericalMercator.ToLonLat(x, y);
                    heights[row * GridSize + column] = (float)(ReadLocalElevation(latitude, longitude, openTiles) ?? float.NaN);
                }
            }

            return heights;
        }

        /// <summary>Reads an already-downloaded GeoTIFF only. This method never starts a network request.</summary>
        private static double? ReadLocalElevation(double latitude, double longitude, Dictionary<string, GeoTiff> openTiles)
        {
            var position = new GPXUtils.Position(latitude, longitude, 0, false, null);
            var tile = GPXUtils.GPXUtils.GetTileRange(Fragment_Preferences.Elevation_Tile_Zoom, position)?.FirstOrDefault();
            if (tile == null)
            {
                return null;
            }

            string file = System.IO.Path.Combine(Fragment_Preferences.LiveData, Fragment_Preferences.GeoTiffFolder,
                $"{tile.Zoom}-{tile.X}-{tile.Y}.tif");
            if (!File.Exists(file))
            {
                return null;
            }

            if (!openTiles.TryGetValue(file, out GeoTiff? geoTiff))
            {
                geoTiff = new GeoTiff(file);
                openTiles.Add(file, geoTiff);
            }

            try
            {
                var (easting, northing) = SphericalMercator.FromLonLat(longitude, latitude);
                float elevation = geoTiff.GetElevationAtLatLon(northing, easting);
                return float.IsFinite(elevation) && elevation > -1000 && elevation < 10000 ? elevation : null;
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "Fragment_gpx_3d - No elevation sample at {Latitude}, {Longitude}", latitude, longitude);
                return null;
            }
        }

        private void ShowError(Android.Views.View view, string message)
        {
            if (!IsAdded)
            {
                return;
            }

            Toast.MakeText(view.Context, message, ToastLength.Long)?.Show();
            ParentFragmentManager?.PopBackStack();
        }

        public override void OnDestroyView()
        {
            if (_webView != null)
            {
                _webView.LoadUrl("about:blank");
                _webView.StopLoading();
                _webView.Destroy();
                _webView = null;
            }

            base.OnDestroyView();
        }

        private const string ViewerHtml = """
<!doctype html>
<html>
<head>
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline';">
<style>
html,body{margin:0;width:100%;height:100%;overflow:hidden;background:#dce8ef;font-family:sans-serif}
canvas{display:block;width:100%;height:100%;touch-action:none}
#hint{position:fixed;top:10px;left:10px;padding:7px 10px;border-radius:6px;background:#ffffffd9;color:#263746;font-size:12px;pointer-events:none}
</style>
</head>
<body>
<canvas id="view"></canvas><div id="hint">Drag to rotate · pinch to zoom · double-tap to reset</div>
<script>
'use strict';
const data=__GPX_DATA__;
const canvas=document.getElementById('view');
const ctx=canvas.getContext('2d',{alpha:false});
let yaw=-0.35,pitch=0.82,zoom=1,panX=0,panY=0;
let pointers=new Map(),lastPinch=0,lastCenter=null;
const n=data.grid,stepX=(data.maxX-data.minX)/(n-1),stepZ=(data.maxY-data.minY)/(n-1);
const minH=Math.min(...data.heights),maxH=Math.max(...data.heights),baseH=(minH+maxH)/2;
const routeColor=({Red:'#e53935',Blue:'#1565c0',Green:'#2e7d32',Orange:'#ef6c00',Purple:'#8e24aa',Black:'#202124'}[data.color]||'#d32f2f');
function resize(){const dpr=Math.min(devicePixelRatio||1,2);canvas.width=Math.max(1,Math.round(canvas.clientWidth*dpr));canvas.height=Math.max(1,Math.round(canvas.clientHeight*dpr));draw();}
function project(x,z,h,scale,cx,cy){
 const c=Math.cos(yaw),s=Math.sin(yaw),xx=x*c-z*s,zz=x*s+z*c;
 const v=(h-baseH)*1.5;
 const sy=v*Math.cos(pitch)-zz*Math.sin(pitch);
 return {x:cx+xx*scale,y:cy-sy*scale,depth:zz*Math.cos(pitch)+v*Math.sin(pitch)};
}
function terrainColor(h,light){
 let t=(h-minH)/Math.max(1,maxH-minH),r,g,b;
 if(t<.45){let q=t/.45;r=72+q*48;g=112+q*48;b=65+q*8;}
 else if(t<.78){let q=(t-.45)/.33;r=120+q*45;g=160-q*8;b=73+q*22;}
 else{let q=(t-.78)/.22;r=165+q*48;g=152+q*52;b=112+q*78;}
 return 'rgb('+Math.round(r*light)+','+Math.round(g*light)+','+Math.round(b*light)+')';
}
function draw(){
 if(!canvas.width||!canvas.height)return;
 const w=canvas.width,h=canvas.height;ctx.fillStyle='#dce8ef';ctx.fillRect(0,0,w,h);
 const extent=Math.max(data.maxX-data.minX,data.maxY-data.minY,1);
 const scale=Math.min(w,h*.95)/extent*.92*zoom;
 const cx=w/2+panX,cy=h*.53+panY;
 const vertices=new Array(n*n);
 for(let r=0;r<n;r++)for(let c=0;c<n;c++){
  let x=data.minX+c*stepX,z=data.maxY-r*stepZ,e=data.heights[r*n+c];
  vertices[r*n+c]=project(x,z,e,scale,cx,cy);
 }
 const faces=[];
 for(let r=0;r<n-1;r++)for(let c=0;c<n-1;c++){let a=r*n+c,b=a+1,d=(r+1)*n+c+1,e=d-1;faces.push([a,e,b],[b,e,d]);}
 faces.sort((a,b)=>(vertices[a[0]].depth+vertices[a[1]].depth+vertices[a[2]].depth)-(vertices[b[0]].depth+vertices[b[1]].depth+vertices[b[2]].depth));
 const depthScale=.5,dw=Math.max(1,Math.ceil(w*depthScale)),dh=Math.max(1,Math.ceil(h*depthScale));
 const depthBuffer=new Float32Array(dw*dh);depthBuffer.fill(-Infinity);
 function rasterDepth(p){
  const q=p.map(v=>({x:v.x*depthScale,y:v.y*depthScale,depth:v.depth}));
  const area=(q[1].x-q[0].x)*(q[2].y-q[0].y)-(q[1].y-q[0].y)*(q[2].x-q[0].x);if(Math.abs(area)<.001)return;
  const x0=Math.max(0,Math.floor(Math.min(q[0].x,q[1].x,q[2].x))),x1=Math.min(dw-1,Math.ceil(Math.max(q[0].x,q[1].x,q[2].x)));
  const y0=Math.max(0,Math.floor(Math.min(q[0].y,q[1].y,q[2].y))),y1=Math.min(dh-1,Math.ceil(Math.max(q[0].y,q[1].y,q[2].y)));
  for(let y=y0;y<=y1;y++)for(let x=x0;x<=x1;x++){const px=x+.5,py=y+.5;
   const a=((q[1].x-px)*(q[2].y-py)-(q[1].y-py)*(q[2].x-px))/area;
   const b=((q[2].x-px)*(q[0].y-py)-(q[2].y-py)*(q[0].x-px))/area,c=1-a-b;
   if(a>=0&&b>=0&&c>=0){const k=y*dw+x,z=a*q[0].depth+b*q[1].depth+c*q[2].depth;if(z>depthBuffer[k])depthBuffer[k]=z;}
  }
 }
 for(const face of faces){const p=face.map(i=>vertices[i]),elev=face.reduce((v,i)=>v+data.heights[i],0)/3;
  const light=.86+Math.min(.18,Math.abs((p[1].x-p[0].x)*(p[2].y-p[0].y)-(p[1].y-p[0].y)*(p[2].x-p[0].x))/Math.max(1,scale*scale)*.12);
  ctx.beginPath();ctx.moveTo(p[0].x,p[0].y);ctx.lineTo(p[1].x,p[1].y);ctx.lineTo(p[2].x,p[2].y);ctx.closePath();ctx.fillStyle=terrainColor(elev,light);ctx.fill();rasterDepth(p);
 }
 function drawVisibleLine(points,color,width,heightOffset){
  ctx.strokeStyle=color;ctx.lineWidth=width;ctx.lineJoin='round';ctx.lineCap='round';
  for(let i=1;i<points.length;i++){const a=project(points[i-1].x,points[i-1].z,points[i-1].h+heightOffset,scale,cx,cy),b=project(points[i].x,points[i].z,points[i].h+heightOffset,scale,cx,cy);
   const steps=Math.max(1,Math.ceil(Math.hypot(b.x-a.x,b.y-a.y)/2));ctx.beginPath();let drawing=false;
   for(let j=0;j<=steps;j++){const t=j/steps,x=a.x+(b.x-a.x)*t,y=a.y+(b.y-a.y)*t,z=a.depth+(b.depth-a.depth)*t,ix=Math.round(x*depthScale),iy=Math.round(y*depthScale);
    const visible=ix>=0&&ix<dw&&iy>=0&&iy<dh&&z>=depthBuffer[iy*dw+ix]-1.5;
    if(visible){if(!drawing){ctx.moveTo(x,y);drawing=true;}else ctx.lineTo(x,y);}else{if(drawing)ctx.stroke();ctx.beginPath();drawing=false;}
   }if(drawing)ctx.stroke();
  }
 }
 if(data.pois)for(const poi of data.pois){const p=project(poi.x,poi.z,poi.h+5,scale,cx,cy),ix=Math.round(p.x*depthScale),iy=Math.round(p.y*depthScale);
  if(ix<0||ix>=dw||iy<0||iy>=dh||p.depth<depthBuffer[iy*dw+ix]-1.5)continue;
  ctx.beginPath();ctx.arc(p.x,p.y,6,0,Math.PI*2);ctx.fillStyle='#ffeb3b';ctx.fill();ctx.lineWidth=2;ctx.strokeStyle='#263238';ctx.stroke();
  if(poi.name){ctx.font='12px sans-serif';ctx.textAlign='left';ctx.textBaseline='middle';ctx.lineWidth=3;ctx.strokeStyle='#fff';ctx.strokeText(poi.name,p.x+9,p.y);ctx.fillStyle='#263238';ctx.fillText(poi.name,p.x+9,p.y);}
 }
 drawVisibleLine(data.route,routeColor,Math.max(3,w/260),3);
 ctx.fillStyle='#fff';ctx.strokeStyle=routeColor;ctx.lineWidth=2;
 for(const point of [data.route[0],data.route[data.route.length-1]]){const p=project(point.x,point.z,point.h+4,scale,cx,cy),ix=Math.round(p.x),iy=Math.round(p.y);
  if(ix<0||ix>=w||iy<0||iy>=h||p.depth<depthBuffer[iy*w+ix]-1.5)continue;
  ctx.beginPath();ctx.arc(p.x,p.y,5,0,Math.PI*2);ctx.fill();ctx.stroke();
 }
}
function pointDistance(a,b){return Math.hypot(a.x-b.x,a.y-b.y);}
function midpoint(a,b){return{x:(a.x+b.x)/2,y:(a.y+b.y)/2};}
canvas.addEventListener('pointerdown',e=>{canvas.setPointerCapture(e.pointerId);pointers.set(e.pointerId,{x:e.clientX,y:e.clientY});if(pointers.size===2){const p=[...pointers.values()];lastPinch=pointDistance(p[0],p[1]);lastCenter=midpoint(p[0],p[1]);}});
canvas.addEventListener('pointermove',e=>{
 if(!pointers.has(e.pointerId))return;
 const old=pointers.get(e.pointerId),next={x:e.clientX,y:e.clientY};pointers.set(e.pointerId,next);
 if(pointers.size===1){yaw-=(next.x-old.x)*.009;pitch=Math.max(.12,Math.min(1.48,pitch+(next.y-old.y)*.008));}
 else if(pointers.size>=2){const p=[...pointers.values()],distance=pointDistance(p[0],p[1]),center=midpoint(p[0],p[1]);if(lastPinch>0)zoom=Math.max(.35,Math.min(5,zoom*distance/lastPinch));if(lastCenter){panX+=(center.x-lastCenter.x)*canvas.width/canvas.clientWidth;panY+=(center.y-lastCenter.y)*canvas.height/canvas.clientHeight;}lastPinch=distance;lastCenter=center;}
 draw();
});
function release(e){pointers.delete(e.pointerId);if(pointers.size<2){lastPinch=0;lastCenter=null;}}
canvas.addEventListener('pointerup',release);canvas.addEventListener('pointercancel',release);
canvas.addEventListener('dblclick',()=>{yaw=-.35;pitch=.82;zoom=1;panX=0;panY=0;draw();});
new ResizeObserver(resize).observe(canvas);resize();
</script>
</body>
</html>
""";
    }
}
