from playwright.sync_api import sync_playwright
from PIL import Image; import io, json
src=open("measure.py").read(); pre=src.split("URL = sys.argv[1]; tag = sys.argv[2]")[1].split("GOLD=")[0]
ns={}; exec("import math\n"+pre,ns); de=ns["de2000"]; lab=ns["srgb2lab"]; contrast=ns["contrast"]
GOLD=(0xd4,0xaf,0x37); H=lambda c:'#%02x%02x%02x'%c
FD="--enable-features=WebContentsForceDark:inversion_method/cielab_based/image_behavior/none/foreground_lightness_threshold/150/background_lightness_threshold/0"
import sys
LABELS=[("main-bc1df97e",8766),("pr946-39b23494",8767),("fix",8765)] if len(sys.argv)<2 else [("fix",8765)]
rows=[]
with sync_playwright() as p:
  for label,port in LABELS:
    for mode,args in [("normal",[]),("forced-dark",[FD])]:
      for dev,vp,dpr in [("phone",(390,844),2),("desktop",(1440,900),1)]:
        for scheme in (["dark","light"] if mode=="normal" else ["light"]):
          b=p.chromium.launch(executable_path="/usr/bin/google-chrome",args=args)
          pg=b.new_page(viewport={"width":vp[0],"height":vp[1]},device_scale_factor=dpr,color_scheme=scheme)
          pg.goto(f"http://127.0.0.1:{port}/index.html"); pg.wait_for_timeout(1500)
          pg.add_style_tag(content="*{animation:none!important;transition:none!important}")
          pg.evaluate("document.querySelector('.ask-alpha-launcher')?.removeAttribute('hidden')"); pg.wait_for_timeout(300)
          im=Image.open(io.BytesIO(pg.screenshot())).convert("RGB")
          if (scheme=="dark" and mode=="normal") or mode!="normal": im.save(f"cmp-{label}-{mode}-{dev}.png")
          r={"build":label,"mode":mode,"device":dev,"scheme":scheme}
          bb=pg.locator(".agx-btn--gold >> visible=true").first.bounding_box()
          pts=[(bb["x"]+12,bb["y"]+bb["height"]/2),(bb["x"]+bb["width"]/2,bb["y"]+5),(bb["x"]+bb["width"]-16,bb["y"]+bb["height"]/2)]
          ds=[de(lab(im.getpixel((int(x*dpr),int(y*dpr)))),lab(GOLD)) for x,y in pts]
          r["cta_max_dE"]=round(max(ds),1); r["cta_worst"]=H(im.getpixel((int(pts[ds.index(max(ds))][0]*dpr),int(pts[ds.index(max(ds))][1]*dpr))))
          g=pg.locator(".agx-gold-text >> visible=true").first.bounding_box()
          px=[im.getpixel((x,y)) for x in range(int(g["x"]*dpr),int((g["x"]+g["width"])*dpr),2) for y in range(int(g["y"]*dpr),int((g["y"]+g["height"])*dpr),2)]
          gl=[q for q in px if max(q)-min(q)>90]; d=sorted(de(lab(q),lab(GOLD)) for q in gl)
          r["headline_dE_median"]=round(d[len(d)//2],1); r["headline_dE_p90"]=round(d[int(len(d)*.9)],1)
          m=pg.locator(".ask-alpha-launcher .ask-alpha-mark").first.bounding_box()
          mk=[de(lab(im.getpixel((int((m["x"]+m["width"]*fx)*dpr),int((m["y"]+m["height"]*fy)*dpr)))),lab(GOLD)) for fx,fy in [(.25,.25),(.75,.8),(.2,.7)]]
          r["askalpha_max_dE"]=round(max(mk),1)
          far=lambda pts: max(pts,key=lambda q:abs(sum(q)-sum(GOLD)))
          lp=[im.getpixel((x,y)) for x in range(int((bb["x"]+30)*dpr),int((bb["x"]+bb["width"]-30)*dpr)) for y in range(int((bb["y"]+12)*dpr),int((bb["y"]+bb["height"]-12)*dpr),2)]
          lab_=far(lp); r["cta_label"]=H(lab_); r["cta_label_contrast"]=round(contrast(lab_,GOLD),2)
          mp=[im.getpixel((x,y)) for x in range(int((m["x"]+12)*dpr),int((m["x"]+m["width"]-12)*dpr)) for y in range(int((m["y"]+12)*dpr),int((m["y"]+m["height"]-12)*dpr))]
          g_=far(mp); r["mark_glyph"]=H(g_); r["mark_glyph_contrast"]=round(contrast(g_,GOLD),2)
          rows.append(r); b.close()
json.dump(rows,open("compare.json","w"),indent=1)
for r in rows: print(f'{r["build"]:15} {r["mode"]:11} {r["device"]:7} {r["scheme"]:5} CTA max dE {r["cta_max_dE"]:5} ({r["cta_worst"]})  headline med/p90 {r["headline_dE_median"]}/{r["headline_dE_p90"]}  AskAlpha max dE {r["askalpha_max_dE"]}  label {r["cta_label"]} {r["cta_label_contrast"]}:1  glyph {r["mark_glyph"]} {r["mark_glyph_contrast"]}:1')
print("contrast: gold on hero navy", round(contrast(GOLD,(6,20,44)),2), "| navy text on gold", round(contrast((7,27,51),GOLD),2))
