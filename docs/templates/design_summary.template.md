# Design Summary — <ProjectName>

## Geometry logic

<3–8 sentences: how the generator builds the part from its parameters; which kernel (PicoGK / ShapeKernel / Planar2D / Vascular) and which construction steps.>

<1–2 sentences: which form freedoms the generator leaves open to FluidForge, and what is deliberately fixed (and why).>

## Parameters

| Name | Unit | Min | Max | Physical effect |
| :--- | :--- | ---: | ---: | :--- |
| <ParameterName> | mm | 0.0 | 1.0 | <what a larger value does to flow / stiffness / mass> |

## Boundary zones

<Inlets, outlets, walls, fixed supports, loads and keep-outs; how each is tagged (patch / BoundaryZone name).>

## Modeling assumptions

<Physics simplifications (steady RANS, linear elastic, …), material, load cases, symmetry.>

## Known limitations

<What the model cannot represent; parameter regions known to fail.>
