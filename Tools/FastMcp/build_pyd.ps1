$ErrorActionPreference = "Stop"
Push-Location $PSScriptRoot
try {
    python -m pip install --upgrade cython setuptools wheel
    python setup.py build_ext --inplace
} finally {
    Pop-Location
}
