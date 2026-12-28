import argparse
from collections import Counter
import hashlib
import json
import os
from pathlib import Path
import random
import uuid
from PIL import Image, ImageDraw, ImageFont

parser = argparse.ArgumentParser(description='Generate a disposable desktop cover-scroll library')
parser.add_argument('root', type=Path)
parser.add_argument('count', type=int, choices=range(20, 20001), metavar='20..20000')
parser.add_argument('--stock', choices=('standard', 'mixed'), default='standard')
parser.add_argument('--manifest', type=Path)
args = parser.parse_args()
root, count = args.root.resolve(), args.count
scratch = Path(os.environ["RETROMIND_LOCAL_RUN_DIR"]).resolve(strict=True)
if not root.is_relative_to(scratch) or root == scratch or (root/'retromind_tree.json').exists():
    parser.error('expected a new profile within RETROMIND_LOCAL_RUN_DIR')
label = '3D-Werkstatt · Verpackungen und Medien'
asset_root = root / 'Library' / label.replace(' ','_')
cover = asset_root / 'Cover'
screens = asset_root / 'Screenshot'
art = root / 'Shelf-fixture-assets'
for directory in (cover, screens, art): directory.mkdir(parents=True, exist_ok=True)
font = next((path for path in (
    '/usr/share/fonts/noto/NotoSans-Bold.ttf', '/usr/share/fonts/TTF/DejaVuSans-Bold.ttf',
    '/usr/share/fonts/truetype/noto/NotoSans-Bold.ttf', '/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf',
) if Path(path).is_file()), None)
if font is None:
    parser.error('install Noto Sans Bold or DejaVu Sans Bold')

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

def mixed_artwork():
    colors = ['#572997', '#15675e', '#922b15', '#274b9a']
    sizes = {'Box3D': (520, 610), 'CoverSpine': (100, 550), 'Logo': (450, 180), 'CoverBack': (550, 700)}
    for role, size in sizes.items():
        (asset_root / role).mkdir(exist_ok=True)
        for variant, color in enumerate(colors):
            target = art / f'mix-{role}-{variant}.png'
            if role == 'CoverBack':
                design(target, size, ('#202433', color, '#aeb8ce'), 'FIELD\nREPORT', 'BACK  /  SYNTHETIC ART', variant + 40)
                continue
            image = Image.new('RGBA', size, 'black' if role == 'CoverSpine' else (0, 0, 0, 0))
            draw = ImageDraw.Draw(image)
            if role == 'Box3D':
                draw.polygon([(34, 73), (119, 18), (460, 45), (460, 549), (112, 595), (34, 540)],
                             fill=color, outline='#e6edfe', width=8)
                draw.polygon([(34, 73), (119, 18), (112, 595), (34, 540)], fill='#322943')
                draw.ellipse((145, 130, 414, 380), fill='#92e8ef')
            elif role == 'CoverSpine':
                draw.rectangle((30, 180, 71, 367), fill=color)
            else:
                draw.rounded_rectangle((156, 23, 410, 107), 12, fill=color, outline='#fdc167', width=5)
            image.save(target)


packaging = ('bigbox', 'slimplastic', 'landscape', 'carton', 'jewel', 'cassette', 'steelbook', 'hardcover')
mixed_roles = (('Box3D',), ('CoverSpine',), ('Logo',), ('CoverBack',), ('Logo',), ('Box3D', 'CoverSpine'),
               ('CoverBack',), ('CoverSpine',))
role_types = {'Box3D': 12, 'CoverSpine': 13, 'Logo': 3, 'CoverBack': 14}
if args.stock == 'mixed':
    mixed_artwork()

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
    item = dict(Id=key,Title=display,IsFavorite=i%9==0,Description= ('A relay signal crosses a chain of abandoned stations.' if i==0 else 'Short missions and local scores.' if i==1 else ''),Assets=assets)
    if args.stock == 'mixed':
        item['ShelfPackaging'] = {'Kind': packaging[i % 8]}
        for role in mixed_roles[i % 8]:
            path = asset_root / role / f'{prefix}_{role}_01.png'
            os.link(art / f'mix-{role}-{(i // 8) % 4}.png', path)
            relative = str(path.relative_to(root))
            assets.append(dict(Id=str(uuid.uuid5(uuid.NAMESPACE_URL, relative)), Type=role_types[role], RelativePath=relative))
    items.append(item)
(root/'app_settings.json').write_text(json.dumps({'Version':1,'ItemWidth':250,'IsDarkTheme':True,'BackupOnStartup':False,'EnableAutomaticMetadataBackups':False,'Downloads':{'GameArchiveDisabled':True}}))
tree = root / 'retromind_tree.json'
tree.write_text(json.dumps([{'Id':ident('node'),'Name':label,'Items':items},
                            {'Id':ident('empty'),'Name':'Leere Kategorie','Items':[]}],ensure_ascii=False))

if args.manifest:
    counts = Counter()
    fronts = Counter()
    names = {1: 'Cover', 11: 'Screenshot', **{value: key for key, value in role_types.items()}}
    for index, item in enumerate(items):
        types = {entry['Type'] for entry in item['Assets']}
        counts.update(names[type_] for type_ in types if type_ != 1 or index != 11)
        if 1 in types and index != 11:
            fronts['Original'] += 1
        elif 3 in types:
            fronts['Logo'] += 1
        elif 11 in types:
            fronts['Screenshot'] += 1
        else:
            fronts['Title'] += 1
    images = []
    for path in sorted(art.glob('*.png')):
        with Image.open(path) as image:
            images.append(dict(file=path.name, size=image.size, format=image.format, mode=image.mode,
                               sha256=hashlib.sha256(path.read_bytes()).hexdigest()))
    args.manifest.write_text(json.dumps(dict(
        count=count, stock=args.stock, font=font, fontSha256=hashlib.sha256(Path(font).read_bytes()).hexdigest(),
        treeSha256=hashlib.sha256(tree.read_bytes()).hexdigest(), validAssetCounts=counts, corruptCovers=1,
        fronts=fronts, packaging=Counter(item.get('ShelfPackaging', {}).get('Kind', 'default') for item in items),
        stockModels=count-counts['Box3D'], images=images,
    ), ensure_ascii=False, indent=2) + '\n')
