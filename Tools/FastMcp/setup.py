from setuptools import Extension, setup

try:
    from Cython.Build import cythonize
except ImportError as exc:
    raise SystemExit("Install Cython first: pip install cython") from exc


extensions = [
    Extension("file_tools_core_pyd", ["file_tools_core.py"]),
]


setup(
    name="ollama-model-creator-fastmcp-tools",
    ext_modules=cythonize(extensions, language_level="3"),
)
