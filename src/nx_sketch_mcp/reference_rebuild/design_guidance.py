"""Evidence-scoped, advisory comparisons of editable feature history options.

This module neither changes a plan nor authorizes native execution. Exact
expression identities are required: equality of nominal values is insufficient.
"""
from collections import Counter
import math

# One shared, advisory policy for MCP initialization and every guidance result.
SKETCH_PREFERENCE = (
    "Follow practical manual engineering modeling habits while simplifying modeling steps, "
    "balancing manual-style readability and editability with a concise step count so later "
    "design changes are easy to modify, explicitly not limited to sketches. Use direct native "
    "features and advanced modeling methods whenever appropriate—including datums, holes, "
    "threads, helical grooves, spatial curves, sweeps, revolves, booleans, feature patterns "
    "and mirrors, chamfers, edge blends, parametric or block bindings, and authorized "
    "nx_run_journal advanced modeling—and use native editable sketches when planar "
    "profile edits are genuinely beneficial. Default to plain numeric-constant native NX "
    "expressions (p#=<num>) for sketch driving dimensions and feature parameters so users "
    "can directly double-click dimensions to edit them in NX; create named expressions or "
    "formula links only when parametric linkage is explicitly requested. Organize a clean, "
    "logical, traceable feature tree, preserving independent regions when their edits should "
    "remain independent and coupling shared design intent only when requested."
)


NAMING_PREFERENCE = (
    "Strongly prefer clear, semantic Chinese names in the NX feature tree (Part Navigator / "
    "部件导航器) for sketches, datums, curves, and features so model history is immediately "
    "readable, for example '顶面基准面', '底座轮廓草图', '主体底座拉伸', '主安装孔', "
    "'外缘倒斜角', and '边倒圆'. Pass optional feature_name on supported creation tools (or "
    "call SetName in authorized nx_run_journal scripts), while keeping internal journal_id "
    "and session bindings for object identification."
)


def design_guidance_base():
    """Create a fresh guidance envelope, even when no candidate is available."""
    return {'schema': 'v3-design-guidance/1', 'status': 'advisory_only',
            'execution_approved': False,
            'preferences': [{'id': 'prefer_native_parametric_sketch',
                             'recommendation': SKETCH_PREFERENCE},
                            {'id': 'name_sketches_and_features_by_purpose',
                             'recommendation': NAMING_PREFERENCE}]}


def _is_finite_number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)


def _is_point(value):
    return isinstance(value, list) and len(value) in (2, 3) and all(_is_finite_number(v) for v in value)


def _edge_expression_rows(edge):
    field = 'pole_expressions' if edge.get('kind') == 'spline' else 'point_expressions'
    rows = edge.get(field)
    if field not in edge or rows is None or rows == []:
        return None
    return rows


def _edge_signature(edges):
    return [
        {k: v for k, v in edge.items()
         if not (k in ('point_expressions', 'pole_expressions') and (v is None or v == []))}
        for edge in edges
    ]


def _driven_edges(edges, expressions):
    if not isinstance(edges, list) or not edges:
        return False
    required = {
        'line': {'kind', 'start', 'end'},
        'arc': {'kind', 'start', 'mid', 'end'},
        'spline': {'kind', 'method', 'order', 'knots', 'poles'},
    }
    for edge in edges:
        if not isinstance(edge, dict):
            return False
        kind = edge.get('kind')
        if kind not in required or not required[kind].issubset(edge):
            return False
        wrong_field = 'point_expressions' if kind == 'spline' else 'pole_expressions'
        if wrong_field in edge:
            return False
        if kind == 'line':
            if not (_is_point(edge['start']) and _is_point(edge['end'])):
                return False
        elif kind == 'arc':
            if not (_is_point(edge['start']) and _is_point(edge['mid']) and _is_point(edge['end'])):
                return False
        else:
            poles = edge.get('poles')
            knots = edge.get('knots')
            if (not isinstance(edge['method'], str) or not edge['method'].strip()
                    or type(edge['order']) is not int or edge['order'] < 2
                    or not isinstance(knots, list) or not knots or not all(_is_finite_number(v) for v in knots)
                    or not isinstance(poles, list) or not poles or not all(_is_point(p) for p in poles)):
                return False
        rows = _edge_expression_rows(edge)
        if rows is None:
            continue
        expected = {'line': 2, 'arc': 3}.get(kind)
        if not isinstance(rows, list) or not rows:
            return False
        if expected is not None and len(rows) != expected:
            return False
        if kind == 'spline' and len(rows) != len(edge['poles']):
            return False
        if any(not isinstance(row, list) or len(row) != 3 or
               any(not isinstance(name, str) or expressions.get(name) != 1 for name in row)
               for row in rows):
            return False
    return True


def _layout_members(plan, decision, binding, faces, layout_evidence):
    """Bind only observations belonging to this same supplied snapshot."""
    snapshot = plan.get('p1_snapshot_id')
    construction = plan.get('construction', {})
    members = construction.get('members', []) if isinstance(construction, dict) else []
    if (not isinstance(snapshot, str) or not snapshot or binding.get('snapshot_id') != snapshot
            or not isinstance(members, list) or len(members) != len(faces)):
        return None
    if any(not isinstance(m, dict) or type(m.get('member_index')) is not int
           or not isinstance(m.get('p1_cylinder_face'), str) or not m['p1_cylinder_face'] for m in members):
        return None
    decisions = plan.get('user_decisions', [])
    if not isinstance(decisions, list) or any(isinstance(item, dict) and isinstance(item.get('record'), dict) and isinstance(item['record'].get('source_binding'), dict) and item['record']['source_binding'].get('relation_decision_path') == decision.get('path') for item in decisions):
        return None
    current = {m['member_index']: m['p1_cylinder_face'] for m in members}
    if len(current) != len(members) or len(set(current.values())) != len(members):
        return None
    return list(current.values()) if set(current.values()) == set(faces) else None


def build_design_guidance(plan, groups, *, layout_evidence=None):
    """Compare the actual lowered profile uses and confirmed layout decisions.

    Counts describe the candidate lowering, not measured NX history or proven
    savings. Only exact frame, edge and named driver equality qualifies.
    """
    steps = [step for group in groups for step in group]
    expressions = Counter(s.get('name') for s in steps if s.get('kind') == 'expression')
    profiles = [s for s in steps if s.get('kind') in ('extrude', 'revolve')]
    construction = plan.get('construction', {})
    definitions = construction.get('profiles', {})
    nodes = construction.get('nodes', [])
    identity = {n['id']: n['profile'] for n in nodes if isinstance(n, dict)
                and isinstance(n.get('id'), str) and isinstance(n.get('profile'), str)
                and n['profile'] in definitions} if isinstance(nodes, list) and isinstance(definitions, dict) else {}
    classes = []
    for step in profiles:
        if (not isinstance(step.get('id'), str) or step['id'] not in identity or not isinstance(step.get('frame'), dict)
                or not _driven_edges(step.get('edges'), expressions)):
            continue
        signature = _edge_signature(step['edges'])
        for group in classes:
            if (identity[step['id']] == identity[group[0]['id']] and
                    step['frame'] == group[0]['frame'] and signature == _edge_signature(group[0]['edges'])):
                group.append(step)
                break
        else:
            classes.append([step])
    actions = []
    for group in classes:
        if len(group) < 2:
            continue
        consumers = [s['id'] for s in group]
        duplicate_profiles = len(group) - 1
        profile_id = identity[group[0]['id']]
        driven_flags = [_edge_expression_rows(edge) is not None for edge in group[0]['edges']]
        if all(driven_flags):
            basis_head = ('Same source profile identity (' + profile_id + '), identical ordered profile '
                          'definitions, coordinate frame and named point drivers in the lowered steps.')
            estimated_benefit = {
                'duplicate_profile_instances': duplicate_profiles,
                'duplicate_curve_producing_features': duplicate_profiles * len(group[0]['edges']),
                'definition': ('For the UG11 driven-profile route, one curve-producing feature per edge '
                               'per consumer; excludes operations, points, expressions and section objects. '
                               'Estimate assumes one shared curve set is supported.'),
            }
        elif any(driven_flags):
            basis_head = ('Same source profile identity (' + profile_id + '), identical ordered profile '
                          'definitions, coordinate frame and explicit point drivers on driven edges in '
                          'the lowered steps.')
            estimated_benefit = {
                'duplicate_profile_instances': duplicate_profiles,
                'status': 'not_estimated',
                'definition': ('Mixed driven and plain numeric constant profile edges; no uniform '
                               'UG11 curve-per-edge feature count is assumed.'),
            }
        else:
            basis_head = ('Same source profile identity (' + profile_id + '), identical ordered plain '
                          'numeric profile definitions and coordinate frame in the lowered steps.')
            estimated_benefit = {
                'duplicate_profile_instances': duplicate_profiles,
                'status': 'not_estimated',
                'definition': ('Plain numeric constant profile edges; no UG11 driven-profile '
                               'curve-per-edge feature count is assumed.'),
            }
        actions.append({
            'action': 'review_shared_profile', 'applicable_to': consumers,
            'basis': [basis_head,
                      'Each listed operation currently creates its own profile curves.'],
            'impact': 'Editing a shared profile would affect every listed consumer; retain separate features if independent edits are required.',
            'estimated_benefit': estimated_benefit,
            'confirm_and_verify': ['Confirm shared design intent for all consumers and their edit propagation.',
                                   'Verify target-version support for reusing the curves, operation behavior, ordering, edits and geometry before changing the history.'],
        })
    # Similar nominal geometry is not evidence of common design identity.
    eligible = [g[0] for g in classes]
    for index, left in enumerate(eligible):
        for right in eligible[index + 1:]:
            if left['frame'] != right['frame']:
                continue
            def geometry(step):
                return [{k: v for k, v in edge.items() if k not in ('point_expressions', 'pole_expressions')}
                        for edge in step['edges']]
            if geometry(left) != geometry(right):
                continue
            left_driven = any(_edge_expression_rows(edge) is not None for edge in left['edges'])
            right_driven = any(_edge_expression_rows(edge) is not None for edge in right['edges'])
            basis_text = ('Nominal profile geometry and frame match, but source profile identity or named drivers differ.'
                          if left_driven or right_driven
                          else 'Nominal plain numeric profile geometry and frame match, but source profile identity differs.')
            actions.append({'action': 'keep_independent', 'applicable_to': [left['id'], right['id']],
                            'basis': [basis_text],
                            'impact': 'Separate construction preserves independent edits; equal initial values do not imply a shared design.',
                            'estimated_benefit': {'status': 'not_estimated', 'definition': 'No merging benefit is claimed.'},
                            'confirm_and_verify': ['If linkage is desired, confirm the design relationship and verify edit propagation before changing it.']})
    decisions = plan.get('user_decisions', [])
    for item in decisions if isinstance(decisions, list) else []:
        if not isinstance(item, dict) or not isinstance(item.get('record'), dict):
            continue
        record = item['record']; scope = record.get('scope'); binding = record.get('observation_binding')
        if (not isinstance(scope, dict) or scope.get('equal_angular_spacing') is not True
                or not isinstance(scope.get('fixed_count'), int) or isinstance(scope.get('fixed_count'), bool)
                or scope['fixed_count'] < 2 or not isinstance(binding, dict)
                or record.get('authority') != 'explicit user reply in this conversation'
                or not isinstance(item.get('path'), str) or not item['path'].strip()):
            continue
        faces = binding.get('source_face_ids'); count = scope['fixed_count']
        snapshot = binding.get('snapshot_id')
        if (not isinstance(faces, list) or len(faces) != count or any(not isinstance(f, str) or not f for f in faces)
                or len(set(faces)) != count or not isinstance(snapshot, str) or not snapshot.strip()
                or not isinstance(binding.get('analysis_path'), str) or not binding['analysis_path'].strip()):
            continue
        current_members = _layout_members(plan, item, binding, faces, layout_evidence)
        if current_members is None:
            continue
        actions.append({
            'action': 'review_circular_pattern', 'applicable_to': current_members,
            'basis': ['Explicit decision confirms equal angular spacing in observation snapshot ' + snapshot + '; the applicable members are mapped to the current plan.',
                      'Analysis: ' + binding['analysis_path'],
                      'Decision: ' + item['path'], 'Current member identities are scoped to P1 snapshot ' + plan['p1_snapshot_id'] + '.'],
            'impact': 'A pattern could couple instances and shorten history; independent instance edits and individual trims may be lost.',
            'estimated_benefit': {'status': 'unknown', 'definition': 'No feature reduction is estimated from axis layout alone.'},
            'confirm_and_verify': ['Confirm complete feature geometry, cut depth, target body, trim, and independent driver intent for every instance.',
                                   'Prove complex pattern capability and edit behavior in the target NX version; verify Boolean order, geometry, regeneration and save/reopen before adoption.'],
        })
    return {**design_guidance_base(), 'actions': actions,
            'limitations': ['Equal nominal values do not establish a shared driver or design identity.',
                            'No candidate is an approved or proven optimization; missing evidence leaves independent construction unchanged.',
                            'Confirmed axis layout alone does not establish interchangeable complete features or native pattern capability.']}
