"""Author the current deployment manual with bundled python-docx; render separately for QA."""
from pathlib import Path
import argparse,re,shutil,xml.etree.ElementTree as ET
from docx import Document
from docx.shared import Cm,Pt,RGBColor
from docx.enum.text import WD_ALIGN_PARAGRAPH
from docx.enum.table import WD_TABLE_ALIGNMENT,WD_CELL_VERTICAL_ALIGNMENT
from docx.oxml import OxmlElement
from docx.oxml.ns import qn
from docx.opc.constants import RELATIONSHIP_TYPE as RT

ROOT=Path(__file__).resolve().parents[1]
version=ET.parse(ROOT/'release/Version.props').getroot().findtext('./PropertyGroup/DBMonitorReleaseVersion')
parser=argparse.ArgumentParser()
parser.add_argument('--source',type=Path)
parser.add_argument('--name',default='安装部署与升级手册')
parser.add_argument('--document-version',help='Independent documentation delivery version; does not change application versions')
parser.add_argument('--output-dir',type=Path)
args=parser.parse_args()
if args.document_version:
    if not re.fullmatch(r'\d+\.\d+\.\d+',args.document_version):parser.error('document version must have three numeric parts')
    version=args.document_version
OUT=args.output_dir or ROOT/'.local/release-staging'/version/'authored-documents'
OUT.mkdir(parents=True,exist_ok=True)
source=args.source or ROOT/f'docs/install-deploy-{version}.md'
COMPANY='四川长虹佳华信息产品有限责任公司'

def font(run,name='Microsoft YaHei',size=None):
    run.font.name=name;run._r.get_or_add_rPr().rFonts.set(qn('w:eastAsia'),'Microsoft YaHei')
    if size:run.font.size=Pt(size)
def inline(p,text,size=None):
    at=0
    for m in re.finditer(r'`([^`]+)`|\*\*([^*]+)\*\*|\[([^\]]+)\]\((https?://[^\s)]+)\)',text):
        if m.start()>at:font(p.add_run(text[at:m.start()]),size=size)
        if m.group(3):
            link=OxmlElement('w:hyperlink');link.set(qn('r:id'),p.part.relate_to(m.group(4),RT.HYPERLINK,is_external=True))
            r=p.add_run(m.group(3));font(r,size=size);r.font.color.rgb=RGBColor.from_string('235789');r.font.underline=True
            link.append(r._r);p._p.append(link)
        else:
            r=p.add_run(m.group(1) or m.group(2));font(r,'Consolas' if m.group(1) else 'Microsoft YaHei',size)
            if m.group(2):r.bold=True
        at=m.end()
    if at<len(text):font(p.add_run(text[at:]),size=size)
def xmltag(name,attrs):
    e=OxmlElement('w:'+name)
    for k,v in attrs.items():e.set(qn('w:'+k),str(v))
    return e
def field(p,value):
    r=p.add_run();r._r.append(xmltag('fldChar',{'fldCharType':'begin'}));i=OxmlElement('w:instrText');i.text=value;r._r.append(i);r._r.append(xmltag('fldChar',{'fldCharType':'end'}));font(r,size=8)

doc=Document();section=doc.sections[0]
# Word's bundled Title style includes a theme-colored bottom border.
# Remove paragraph borders from styles while leaving table borders explicit below.
for style in doc.styles:
    for border in list(style._element.iter(qn('w:pBdr'))):
        border.getparent().remove(border)
section.page_width=Cm(21);section.page_height=Cm(29.7)
section.top_margin=Cm(2);section.bottom_margin=Cm(1.9);section.left_margin=section.right_margin=Cm(1.9)
section.header_distance=section.footer_distance=Cm(.8)
for name in ('Normal','Title','Subtitle','Heading 1','Heading 2','Heading 3','List Bullet','List Number'):
    style=doc.styles[name];style.font.name='Microsoft YaHei';style.font.color.rgb=RGBColor(0,0,0)
    style._element.get_or_add_rPr().rFonts.set(qn('w:eastAsia'),'Microsoft YaHei')
    style.paragraph_format.widow_control=True
doc.styles['Normal'].font.size=Pt(10)
doc.styles['Normal'].paragraph_format.line_spacing=1.25
doc.styles['Normal'].paragraph_format.space_after=Pt(6)
for name,size in [('Title',23),('Heading 1',15),('Heading 2',12),('Heading 3',11)]:
    style=doc.styles[name];style.font.size=Pt(size);style.font.bold=True
    style.paragraph_format.keep_with_next=True;style.paragraph_format.space_before=Pt(14 if name!='Title' else 0);style.paragraph_format.space_after=Pt(8)
code_style=doc.styles.add_style('Code Line',1);code_style.font.name='Consolas';code_style.font.size=Pt(8.5)
code_style._element.get_or_add_rPr().rFonts.set(qn('w:eastAsia'),'Microsoft YaHei')
code_style.paragraph_format.line_spacing=1.05;code_style.paragraph_format.space_after=Pt(0)
code_style.paragraph_format.widow_control=True
header=section.header.paragraphs[0];inline(header,'DB Monitor  v'+version+'   '+args.name,8)
footer=section.footer.paragraphs[0];footer.alignment=WD_ALIGN_PARAGRAPH.RIGHT
inline(footer,COMPANY+'    ',7.5);field(footer,'PAGE');inline(footer,' / ',8);field(footer,'NUMPAGES')

lines=source.read_text(encoding='utf-8').splitlines();i=0
while i<len(lines):
    line=lines[i]
    if not line.strip():i+=1;continue
    if line.strip()=='<!-- pagebreak -->':doc.add_page_break();i+=1;continue
    if line.startswith('```'):
        block=[];i+=1
        while i<len(lines) and not lines[i].startswith('```'):block.append(lines[i]);i+=1
        for n,text in enumerate(block):
            p=doc.add_paragraph(style='Code Line');font(p.add_run(text),'Consolas',8.5)
            # Short command blocks stay together; lengthy upgrade blocks may split between commands.
            p.paragraph_format.keep_with_next=n<len(block)-1 and len(block)<=9
            if n==0:p.paragraph_format.space_before=Pt(4)
            if n==len(block)-1:p.paragraph_format.space_after=Pt(9)
    elif line.startswith('|'):
        rows=[]
        while i<len(lines) and lines[i].startswith('|'):
            cells=[x.strip() for x in lines[i].strip('|').split('|')]
            if not all(re.fullmatch(r'[:\- ]+',x) for x in cells):rows.append(cells)
            i+=1
        i-=1;count=len(rows[0]);widths={2:[4.4,12.8],3:[3.2,6.8,7.2],4:[3.2,4.2,4.1,5.7]}.get(count,[17.2/count]*count)
        table=doc.add_table(rows=0,cols=count);table.autofit=False;table.alignment=WD_TABLE_ALIGNMENT.CENTER
        props=table._tbl.tblPr;props.append(xmltag('tblBorders',{}))
        borders=props.find(qn('w:tblBorders'))
        for side in ('top','left','bottom','right','insideH','insideV'):borders.append(xmltag(side,{'val':'single','sz':4,'color':'D9D9D9'}))
        for col,w in zip(table.columns,widths):col.width=Cm(w)
        for ri,row in enumerate(rows):
            cells=table.add_row().cells
            table.rows[-1]._tr.get_or_add_trPr().append(xmltag('cantSplit',{}))
            if ri==0:table.rows[-1]._tr.get_or_add_trPr().append(xmltag('tblHeader',{}))
            for ci,value in enumerate(row):
                c=cells[ci];c.width=Cm(widths[ci]);c.vertical_alignment=WD_CELL_VERTICAL_ALIGNMENT.CENTER
                pr=c._tc.get_or_add_tcPr();margins=xmltag('tcMar',{})
                for side,n in [('top',80),('bottom',80),('left',90),('right',90)]:margins.append(xmltag(side,{'w':n,'type':'dxa'}))
                pr.append(margins);pr.append(xmltag('shd',{'fill':'DDEBF3' if ri==0 else 'FFFFFF'}))
                p=c.paragraphs[0];p.paragraph_format.line_spacing=1.15;p.paragraph_format.space_after=Pt(0)
                inline(p,value,9)
                if ri==0:
                    for r in p.runs:r.bold=True
        p=doc.add_paragraph();p.paragraph_format.space_after=Pt(2);p.paragraph_format.space_before=Pt(0);p.paragraph_format.line_spacing=Pt(3)
    elif line.startswith('# '):doc.add_paragraph(line[2:],'Title')
    elif line.startswith('## '):doc.add_heading(line[3:],level=1)
    elif line.startswith('### '):doc.add_heading(line[4:],level=2)
    elif line.startswith('- '):inline(doc.add_paragraph(style='List Bullet'),line[2:])
    else:
        p=doc.add_paragraph();inline(p,line)
        if re.match(r'^\d+\. ',line):p.paragraph_format.left_indent=Cm(.5);p.paragraph_format.first_line_indent=Cm(-.5)
    i+=1
doc.core_properties.title='DB Monitor '+args.name;doc.core_properties.author=COMPANY;doc.core_properties.version=version
doc.core_properties.subject='DB Monitor 部署与使用'
path=OUT/(args.name+'.docx');doc.save(path)
shutil.copy2(source,OUT/(args.name+'.md'))
for p in (ROOT/f'docs/delivery-{version}').glob('*.md'):shutil.copy2(p,OUT/p.name)
print('Authored '+str(path))
