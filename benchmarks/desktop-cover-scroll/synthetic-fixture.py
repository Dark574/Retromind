import json
import os
from pathlib import Path
import random
import sys
import uuid
from PIL import Image, ImageDraw, ImageFont

root, count = Path(sys.argv[1]), int(sys.argv[2])
root=root.resolve()
scratch = Path(os.environ["RETROMIND_LOCAL_RUN_DIR"]).resolve(strict=True)
assert root.is_relative_to(scratch) and root != scratch and not (root/'retromind_tree.json').exists()
label = '3D-Werkstatt · Verpackungen und Medien'
asset_root = root / 'Library' / label.replace(' ','_')
cover = asset_root / 'Cover'
screens = asset_root / 'Screenshot'
art = root / 'Shelf-fixture-assets'
for directory in (cover, screens, art): directory.mkdir(parents=True, exist_ok=True)
font = '/usr/share/fonts/noto/NotoSans-Bold.ttf'
if not Path(font).exists():
    font='/usr/share/fonts/TTF/DejaVuSans-Bold.ttf'

def design(target, size, colors, title, caption, variant):
    image = Image.new('RGB', size, colors[0]); draw = ImageDraw.Draw(image)
    width,height=size
    draw.rectangle((0,0,width-1,height-1), outline=colors[1], width=max(3,width//125))
    rng=random.Random(variant)
    for i in range(120):
        x,y=rng.randrange(width),rng.randrange(height)
        draw.point((x,y),fill=colors[2])
    if width>100:
        cx,cy=width*.53,height*.47
        for i in range(11):
            radius=width*(.12+i*.026)
            if i%2==0: draw.ellipse((cx-radius,cy-radius*.67,cx+radius,cy+radius*.67), outline=colors[1], width=1+i//3)
        for i in range(8):
            x=i*width/7
            draw.line((cx, cy, x, height*.83),fill=colors[2],width=2)
        draw.rectangle((width*.075,height*.068,width*.31,height*.075),fill=colors[1])
        title_size=min(int(width/7),90)
    else:
        title_size=14
    family=ImageFont.truetype(font, title_size)
    foot=ImageFont.truetype(font, max(10,width//27))
    lines=title.split('\n')
    for i,line in enumerate(lines):
        draw.text((int(width*.08),int(height*(.57 if len(lines)>1 else .68))+i*int(title_size*.95)),line,font=family,fill='#fdf7e9',stroke_width=1,stroke_fill=colors[0])
    draw.text((int(width*.08),int(height*.9)),caption,fill=colors[1],font=foot)
    image.save(target, optimize=True)

cases=[('Aster Relay','BigBox',(570,770),('#141c2b','#fab14a','#43516a'),'ASTER\nRELAY','PC  /  FIELD EDITION'),
       ('Broadcast 99','Jewel',(590,590),('#3c1b33','#f78cbc','#975777'),'BROADCAST\n99','PLAYSTATION  /  DISC 01'),
       ('Cinder Run','Landscape',(800,480),('#193830','#aee89c','#427956'),'CINDER RUN','SNES  /  ACTION CARTRIDGE'),
       ('D · 1nvader','Carton',(550,700),('#171931','#9ef1e3','#565da4'),'1NVADER','C64  /  ARCADE')]
def ident(value): return str(uuid.uuid5(uuid.NAMESPACE_URL,'retromind-3d.1/'+value))
def asset(kind, path): return dict(Id=ident(path.name+'-'+str(kind)),Type=kind,RelativePath=str(path.relative_to(root)))

items=[]
for i in range(count):
    title,kind,size,palette,words,caption=cases[i%4]
    key=ident(str(i))
    if i<4:
        design(art/f'front-{i}.png',size,palette,words,caption,i)
        design(art/f'screen-{i}.png',(500,280),palette,'FIELD LOG','SYNTHETIC SCENE',i+20)
    display = title if i<4 else f'Fixture {i:05d} · {title}'
    prefix = display.replace(' ','_') + '__' + key.replace('-','')[:8].upper()
    assets = []
    if i<4 or i%11:
        path = cover / f'{prefix}_Cover_01.png'
        os.link(art/f'front-{i%4}.png', path)
        assets.append(asset(1,path))
    if i<4 and i!=1:
        path = screens / f'{prefix}_Screenshot_01.png'
        os.link(art/f'screen-{i}.png', path)
        assets.append(asset(11,path))
    if i == 11:
        path = cover / f'{prefix}_Cover_01.png'
        path.write_text('The intentionally broken image in the 3D.1 private fixture.')
        assets.append(asset(1,path))
    items.append(dict(Id=key,Title=display,IsFavorite=i%9==0,Description= ('A relay signal crosses a chain of abandoned stations.' if i==0 else 'Short missions and local scores.' if i==1 else ''),Assets=assets))
(root/'app_settings.json').write_text(json.dumps({'Version':1,'ItemWidth':250,'IsDarkTheme':True,'BackupOnStartup':False,'EnableAutomaticMetadataBackups':False,'Downloads':{'GameArchiveDisabled':True}}))
(root/'retromind_tree.json').write_text(json.dumps([{'Id':ident('node'),'Name':label,'Items':items},
                                                   {'Id':ident('empty'),'Name':'Leere Kategorie','Items':[]}],ensure_ascii=False))
