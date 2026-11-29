using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DXSharp.Houdini.Studio;

internal readonly record struct SyncedView(Matrix4x4 ToCamera, Matrix4x4 ToPixels, int Width, int Height, bool Perspective);

internal sealed class PreviewRasterizer {
    private int _width, _height;
    private int[] _pixels = [];
    private float[] _depth = [];
    private Vector3[] _projected = [];
    private WriteableBitmap? _bitmap;
    private const int Background = unchecked((int)0xff101c29);
    private const int EdgeColor = unchecked((int)0xff69b6d5);

    public WriteableBitmap Render(int width, int height, Vector3[] points, (int A,int B)[] edges,
        int[] triangles, Vector3[] colors, Vector3[] normals, Vector2[] uv, Matrix4x4 rotation,
        double zoom, double panX, double panY, int mode, int debugMode, SyncedView? view=null, bool showGrid=false) {
        width = Math.Clamp(width, 1, 1280);
        height = Math.Clamp(height, 1, 900);
        if (_bitmap is null || width != _width || height != _height) {
            _width = width; _height = height;
            _pixels = new int[width*height]; _depth = new float[width*height];
            _bitmap = new WriteableBitmap(width,height);
        }
        Array.Fill(_pixels, Background);
        Array.Fill(_depth, float.NegativeInfinity);
        Vector3 lo = points.Length == 0 ? new(-1) : points[0], hi = points.Length == 0 ? new(1) : points[0];
        foreach (var point in points) { lo = Vector3.Min(lo, point); hi = Vector3.Max(hi, point); }
        Vector3 center = (lo + hi) * .5f;
        float radius = Math.Max((hi - lo).Length() * .5f, 1e-6f);
        float scale = (float)(Math.Min(width, height) * .45 * zoom / radius);
        Vector3 Project(Vector3 point) {
            if (view is SyncedView v) {
                var camera = Vector4.Transform(new Vector4(point, 1), v.ToCamera);
                var pixel = Vector4.Transform(camera, v.ToPixels);
                if (!float.IsFinite(pixel.W) || Math.Abs(pixel.W) < 1e-6f || (v.Perspective && camera.Z >= -1e-5f))
                    return new(float.NaN);
                float fit = Math.Min(width / (float)Math.Max(1, v.Width), height / (float)Math.Max(1, v.Height));
                return new((pixel.X / pixel.W - v.Width * .5f) * fit + width * .5f,
                    height * .5f - (pixel.Y / pixel.W - v.Height * .5f) * fit, v.Perspective ? -1 / camera.Z : camera.Z);
            }
            var p = Vector3.Transform(point - center, rotation) * scale;
            return new(p.X + width * .5f + (float)panX, height * .5f - p.Y + (float)panY, p.Z);
        }
        if (points.Length != 0) {
            if (_projected.Length != points.Length) _projected = new Vector3[points.Length];
            for (int i=0;i<points.Length;i++) _projected[i] = Project(points[i]);
            if (mode != 0) {
                bool hasNormals = normals.Length == points.Length;
                bool hasColors = colors.Length == points.Length;
                bool showUv = debugMode == 3 && uv.Length == points.Length;
                var cameraMatrix = view?.ToCamera ?? rotation;
                var normalMatrix = Matrix4x4.Invert(cameraMatrix, out var inverse)
                    ? Matrix4x4.Transpose(inverse) : rotation;
                var light = Vector3.Normalize(new Vector3(-.35f,.45f,1));
                for (int i=0;i+2<triangles.Length;i+=3) {
                    int ia=triangles[i], ib=triangles[i+1], ic=triangles[i+2];
                    var a=_projected[ia]; var b=_projected[ib]; var c=_projected[ic];
                    if(!Finite(a)||!Finite(b)||!Finite(c)) continue;
                    var face = Vector3.TransformNormal(Vector3.Cross(points[ib]-points[ia], points[ic]-points[ia]), normalMatrix);
                    if (face.LengthSquared() < 1e-20f || !Finite(face)) continue;
                    face = Vector3.Normalize(face);
                    Vector3 CornerColor(int index) {
                        var normal = hasNormals ? Vector3.TransformNormal(normals[index], normalMatrix) : face;
                        normal = Finite(normal) && normal.LengthSquared() > 1e-20f ? Vector3.Normalize(normal) : face;
                        var color = hasColors ? colors[index] : new Vector3(.52f,.72f,.79f);
                        return debugMode switch {
                            1 => color,
                            2 => normal * .5f + new Vector3(.5f),
                            _ => color * (.28f+.72f*Math.Abs(Vector3.Dot(normal,light)))
                        };
                    }
                    Triangle(a,b,c,CornerColor(ia),CornerColor(ib),CornerColor(ic),
                        showUv ? (uv[ia],uv[ib],uv[ic]) : null, view is { Perspective: true });
                }
            }
            if (mode != 1 || triangles.Length==0)
                foreach (var (a,b) in edges) Line(_projected[a],_projected[b],mode==2 && triangles.Length>0,view.HasValue?0.0001f:2f);
            if (edges.Length==0 && triangles.Length==0)
                foreach (var p in _projected) {
                    if(!Finite(p))continue;
                    int x=(int)p.X,y=(int)p.Y;
                    if ((uint)x<(uint)width && (uint)y<(uint)height) _pixels[y*width+x]=EdgeColor;
                }
        }
        if (showGrid) DrawGrid(Project, center, radius, view);
        using var stream=_bitmap.PixelBuffer.AsStream();
        stream.Position=0;
        stream.Write(MemoryMarshal.AsBytes(_pixels.AsSpan()));
        _bitmap.Invalidate();
        return _bitmap;
    }

    private void DrawGrid(Func<Vector3,Vector3> project, Vector3 center, float radius, SyncedView? view) {
        float step = MathF.Pow(10, MathF.Floor(MathF.Log10(radius)));
        float x = MathF.Round(center.X / step) * step, z = MathF.Round(center.Z / step) * step;
        const int extent = 20;
        void GroundLine(Vector3 a, Vector3 b, int color) {
            if (view is { Perspective: true } camera) {
                float az = Vector3.Transform(a, camera.ToCamera).Z;
                float bz = Vector3.Transform(b, camera.ToCamera).Z;
                const float near = -.001f;
                if (az > near && bz > near) return;
                if (az > near) a = Vector3.Lerp(a, b, (near - az) / (bz - az));
                else if (bz > near) b = Vector3.Lerp(a, b, (near - az) / (bz - az));
            }
            Line(project(a), project(b), true, 0, color, smooth:true);
        }
        for (int i = -extent; i <= extent; i++) {
            float px = x + i * step, pz = z + i * step;
            GroundLine(new(px, 0, z - extent * step), new(px, 0, z + extent * step),
                MathF.Abs(px) < step * .01f ? unchecked((int)0xff5376ac) : unchecked((int)0xff304352));
            GroundLine(new(x - extent * step, 0, pz), new(x + extent * step, 0, pz),
                MathF.Abs(pz) < step * .01f ? unchecked((int)0xffac6459) : unchecked((int)0xff304352));
        }
    }
    private static float Cross(Vector3 a,Vector3 b,float x,float y) =>
        (b.X-a.X)*(y-a.Y)-(b.Y-a.Y)*(x-a.X);

    private void Triangle(Vector3 a,Vector3 b,Vector3 c,Vector3 ca,Vector3 cb,Vector3 cc,
        (Vector2 A, Vector2 B, Vector2 C)? uv, bool perspective) {
        float area=Cross(a,b,c.X,c.Y);
        if(Math.Abs(area)<1e-6f) return;
        int left=Math.Max(0,(int)MathF.Floor(Math.Min(a.X,Math.Min(b.X,c.X))));
        int right=Math.Min(_width-1,(int)MathF.Ceiling(Math.Max(a.X,Math.Max(b.X,c.X))));
        int top=Math.Max(0,(int)MathF.Floor(Math.Min(a.Y,Math.Min(b.Y,c.Y))));
        int bottom=Math.Min(_height-1,(int)MathF.Ceiling(Math.Max(a.Y,Math.Max(b.Y,c.Y))));
        for(int y=top;y<=bottom;y++) for(int x=left;x<=right;x++) {
            float u=Cross(b,c,x+.5f,y+.5f)/area,v=Cross(c,a,x+.5f,y+.5f)/area,w=1-u-v;
            if(u<0 || v<0 || w<0) continue;
            float z=u*a.Z+v*b.Z+w*c.Z;
            int index=y*_width+x;
            if(z>_depth[index]) {
                _depth[index]=z;
                if (perspective) {
                    u *= a.Z / z;
                    v *= b.Z / z;
                    w *= c.Z / z;
                }
                var rgb = ca*u+cb*v+cc*w;
                if (uv is { } texcoords) {
                    var st=texcoords.A*u+texcoords.B*v+texcoords.C*w;
                    float tile=MathF.Floor(st.X*10)+MathF.Floor(st.Y*10);
                    rgb=new Vector3(tile % 2 == 0 ? .8f : .2f);
                }
                rgb=Vector3.Clamp(rgb,Vector3.Zero,Vector3.One);
                _pixels[index]=unchecked((int)0xff000000)|((int)(rgb.X*255)<<16)|((int)(rgb.Y*255)<<8)|(int)(rgb.Z*255);
            }
        }
    }
    private static bool Finite(Vector3 p)=>float.IsFinite(p.X)&&float.IsFinite(p.Y)&&float.IsFinite(p.Z);
    private void Line(Vector3 a,Vector3 b,bool depthTest,float viewDepthTolerance,int color=EdgeColor,bool smooth=false) {
        if(!Finite(a)||!Finite(b))return;
        // Clip to viewport before stepping to bound work even when highly zoomed.
        float dx=b.X-a.X,dy=b.Y-a.Y,low=0,high=1;
        if(!Clip(-dx,a.X,ref low,ref high)||!Clip(dx,_width-1-a.X,ref low,ref high)||
           !Clip(-dy,a.Y,ref low,ref high)||!Clip(dy,_height-1-a.Y,ref low,ref high)) return;
        if (smooth) {
            bool steep = Math.Abs(dy) > Math.Abs(dx);
            float start = steep ? a.Y : a.X, change = steep ? dy : dx;
            if (Math.Abs(change) < 1e-6f) return;
            float startPixel = start + change * low, endPixel = start + change * high;
            for (int major = (int)MathF.Ceiling(Math.Min(startPixel,endPixel));
                 major <= (int)MathF.Floor(Math.Max(startPixel,endPixel)); major++) {
                var p = Vector3.Lerp(a,b,(major-start)/change);
                float minor = steep ? p.X : p.Y;
                int floor = (int)MathF.Floor(minor);
                float fraction = minor-floor;
                GridPixel(steep ? floor : major,steep ? major : floor,p.Z,color,1-fraction);
                GridPixel(steep ? floor+1 : major,steep ? major : floor+1,p.Z,color,fraction);
            }
            return;
        }
        int count=Math.Max(1,(int)MathF.Ceiling(Math.Max(Math.Abs(dx),Math.Abs(dy))*(high-low)));
        for(int i=0;i<=count;i++) {
            var p=Vector3.Lerp(a,b,low+(high-low)*i/count);
            int x=(int)MathF.Round(p.X),y=(int)MathF.Round(p.Y);
            if((uint)x>=(uint)_width||(uint)y>=(uint)_height) continue;
            int k=y*_width+x;
            if(!depthTest || p.Z+(viewDepthTolerance)>=_depth[k]) _pixels[k]=color;
        }
    }
    private void GridPixel(int x,int y,float z,int color,float coverage) {
        if ((uint)x >= (uint)_width || (uint)y >= (uint)_height || coverage <= 0) return;
        int k = y * _width + x;
        if (z < _depth[k]) return;
        int background = _pixels[k];
        int Blend(int shift) {
            int from = (background >> shift) & 255, to = (color >> shift) & 255;
            return (int)MathF.Round(from + (to - from) * coverage);
        }
        _pixels[k] = unchecked((int)0xff000000) | (Blend(16) << 16) | (Blend(8) << 8) | Blend(0);
    }
    private static bool Clip(float p,float q,ref float low,ref float high) {
        if(p==0) return q>=0;
        float t=q/p;
        if(p<0) low=Math.Max(low,t); else high=Math.Min(high,t);
        return low<=high;
    }
}
