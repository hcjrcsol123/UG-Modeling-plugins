"""Create a small independent millimeter AP214 solid for live STEP translation tests."""

import argparse
from pathlib import Path


def write_box(path, corner, size):
    records = []

    def add(text):
        records.append(text)
        return f'#{len(records)}'

    def xyz(values):
        return '(' + ','.join(format(value, '.10f').rstrip('0') for value in values) + ')'

    def direction(values):
        return add(f"DIRECTION('',{xyz(values)})")

    app = add("APPLICATION_CONTEXT('automotive design')")
    add(f"APPLICATION_PROTOCOL_DEFINITION('international standard','automotive_design',2000,{app})")
    pd_context = add(f"PRODUCT_DEFINITION_CONTEXT('part definition',{app},'design')")
    product_context = add(f"PRODUCT_CONTEXT('',{app},'mechanical')")
    product = add(f"PRODUCT('fixture','Independent translation solid','',({product_context}))")
    formation = add(f"PRODUCT_DEFINITION_FORMATION('','',{product})")
    definition = add(f"PRODUCT_DEFINITION('design','',{formation},{pd_context})")
    shape = add(f"PRODUCT_DEFINITION_SHAPE('','',{definition})")
    lengths = add('(LENGTH_UNIT() NAMED_UNIT(*) SI_UNIT(.MILLI.,.METRE.))')
    angles = add('(NAMED_UNIT(*) PLANE_ANGLE_UNIT() SI_UNIT($,.RADIAN.))')
    solid_angles = add('(NAMED_UNIT(*) SI_UNIT($,.STERADIAN.) SOLID_ANGLE_UNIT())')
    tolerance = add(f"UNCERTAINTY_MEASURE_WITH_UNIT(LENGTH_MEASURE(0.000001),{lengths},'distance_accuracy_value','')")
    context = add(f"(GEOMETRIC_REPRESENTATION_CONTEXT(3) GLOBAL_UNCERTAINTY_ASSIGNED_CONTEXT(({tolerance})) "
                  f"GLOBAL_UNIT_ASSIGNED_CONTEXT(({lengths},{angles},{solid_angles})) REPRESENTATION_CONTEXT('',''))")

    corners = [(0, 0, 0), (1, 0, 0), (1, 1, 0), (0, 1, 0),
               (0, 0, 1), (1, 0, 1), (1, 1, 1), (0, 1, 1)]
    positions = [tuple(a + k * d for a, k, d in zip(corner, unit_corner, size)) for unit_corner in corners]
    points = [add(f"CARTESIAN_POINT('',{xyz(position)})") for position in positions]
    vertices = [add(f"VERTEX_POINT('',{point})") for point in points]
    edges = {}
    faces = []
    for indices, normal, x_axis in (
        ((0, 3, 2, 1), (0, 0, -1), (1, 0, 0)), ((4, 5, 6, 7), (0, 0, 1), (1, 0, 0)),
        ((0, 1, 5, 4), (0, -1, 0), (1, 0, 0)), ((2, 3, 7, 6), (0, 1, 0), (1, 0, 0)),
        ((1, 2, 6, 5), (1, 0, 0), (0, 1, 0)), ((3, 0, 4, 7), (-1, 0, 0), (0, 1, 0)),
    ):
        oriented = []
        for start, end in zip(indices, indices[1:] + indices[:1]):
            low, high = sorted((start, end))
            if (low, high) not in edges:
                delta = tuple(b - a for a, b in zip(positions[low], positions[high]))
                magnitude = sum(abs(value) for value in delta)
                edge_direction = direction(value / magnitude for value in delta)
                vector = add(f"VECTOR('',{edge_direction},{magnitude:.10f})")
                line = add(f"LINE('',{points[low]},{vector})")
                edges[low, high] = add(f"EDGE_CURVE('',{vertices[low]},{vertices[high]},{line},.T.)")
            sense = '.T.' if start == low else '.F.'
            oriented.append(add(f"ORIENTED_EDGE('',*,*,{edges[low, high]},{sense})"))
        loop = add(f"EDGE_LOOP('',({','.join(oriented)}))")
        bound = add(f"FACE_OUTER_BOUND('',{loop},.T.)")
        placement = add(f"AXIS2_PLACEMENT_3D('',{points[indices[0]]},{direction(normal)},{direction(x_axis)})")
        plane = add(f"PLANE('',{placement})")
        faces.append(add(f"ADVANCED_FACE('',({bound}),{plane},.T.)"))
    shell = add(f"CLOSED_SHELL('',({','.join(faces)}))")
    body = add(f"MANIFOLD_SOLID_BREP('independent solid',{shell})")
    representation = add(f"ADVANCED_BREP_SHAPE_REPRESENTATION('',({body}),{context})")
    add(f'SHAPE_DEFINITION_REPRESENTATION({shape},{representation})')
    with path.open('x', encoding='ascii') as stream:
        stream.write("ISO-10303-21;\nHEADER;\nFILE_DESCRIPTION(('Independent test solid'),'2;1');\n"
                     "FILE_NAME('fixture.step','2026-11-22T00:00:00',(''),(''),'','NX Sketch MCP acceptance','');\n"
                     "FILE_SCHEMA(('AUTOMOTIVE_DESIGN'));\nENDSEC;\nDATA;\n")
        for index, record in enumerate(records, start=1):
            stream.write(f'#{index}={record};\n')
        stream.write('ENDSEC;\nEND-ISO-10303-21;\n')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output', type=Path)
    parser.add_argument('--corner', type=float, nargs=3, required=True)
    parser.add_argument('--size', type=float, nargs=3, required=True)
    args = parser.parse_args()
    write_box(args.output, args.corner, args.size)
