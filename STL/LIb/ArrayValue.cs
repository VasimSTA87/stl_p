using System.Text;

namespace STL.LIb
{
    internal class ArrayValue : Value
    {
        private Value[] elements;

        public ArrayValue(Value[] elements)
        {
            this.elements = elements;
        }

        public ArrayValue(int size)
        {
            if (size < 0)
                throw new System.Exception("Array size must be >= 0.");
            elements = new Value[size];
        }

        public ArrayValue(ArrayValue array)
        {
            if (array == null)
                throw new System.ArgumentNullException(nameof(array));
            elements = new Value[array.elements.Length];
            array.elements.CopyTo(elements, 0);
        }

        public ArrayValue(string text)
        {
            elements = new StringValue[text.Length];
            for(int i = 0; i < text.Length; i++)
                elements[i] = new StringValue(text[i].ToString());
        }
        public int Length()
        {
            return elements.Length;
        }

        public Value[] ToValues()
        {
            Value[] copy = new Value[elements.Length];
            elements.CopyTo(copy, 0);
            return copy;
        }

        public Value GetValue(int index)
        {
            EnsureIndex(index);
            return elements[index];
        }

        public void Set(int index, Value value)
        {
            EnsureIndex(index);
            elements[index] = value;
        }

        public Value GetAt(int[] indices)
        {
            if (indices == null || indices.Length == 0)
                throw new System.Exception("At least one index is required.");

            ArrayValue current = this;
            for (int i = 0; i < indices.Length - 1; i++)
            {
                Value nested = current.GetValue(indices[i]);
                if (!(nested is ArrayValue nestedArray))
                    throw new System.Exception("Array dimension mismatch.");
                current = nestedArray;
            }

            return current.GetValue(indices[indices.Length - 1]);
        }

        public void SetAt(int[] indices, Value value)
        {
            if (indices == null || indices.Length == 0)
                throw new System.Exception("At least one index is required.");

            ArrayValue current = this;
            for (int i = 0; i < indices.Length - 1; i++)
            {
                Value nested = current.GetValue(indices[i]);
                if (!(nested is ArrayValue nestedArray))
                    throw new System.Exception("Array dimension mismatch.");
                current = nestedArray;
            }

            current.Set(indices[indices.Length - 1], value);
        }

        public ArrayValue Append(Value value)
        {
            Value[] next = new Value[elements.Length + 1];
            elements.CopyTo(next, 0);
            next[next.Length - 1] = value;
            elements = next;
            return this;
        }

        public static ArrayValue CreateDimensions(int[] dimensions)
        {
            if (dimensions == null || dimensions.Length == 0)
                throw new System.Exception("Array dimensions are required.");

            return CreateDimension(dimensions, 0);
        }

        private static ArrayValue CreateDimension(int[] dimensions, int dimensionIndex)
        {
            int length = dimensions[dimensionIndex];
            if (length < 0)
                throw new System.Exception("Array dimensions must be >= 0.");

            ArrayValue array = new ArrayValue(length);

            if (dimensionIndex == dimensions.Length - 1)
            {
                for (int i = 0; i < length; i++)
                    array.Set(i, new NullValue());
                return array;
            }

            for (int i = 0; i < length; i++)
                array.Set(i, CreateDimension(dimensions, dimensionIndex + 1));

            return array;
        }

        private void EnsureIndex(int index)
        {
            if ((uint)index >= (uint)elements.Length)
                throw new System.Exception("Array index out of range.");
        }

        public override string ToString()
        {
            StringBuilder stringBuilder = new StringBuilder();
            foreach (Value item in elements)
            {
                stringBuilder.Append(item == null ? "null" : item.ToString());
            }
            return stringBuilder.ToString();
        }
        public bool ToBool()
        {
            throw new System.NotImplementedException();
        }

        public byte ToByte()
        {
            throw new System.NotImplementedException();
        }

        public double ToDouble()
        {
            throw new System.NotImplementedException();
        }

        public int ToInt()
        {
            throw new System.NotImplementedException();
        }

        public long ToLong()
        {
            throw new System.NotImplementedException();
        }

        public short ToShort()
        {
            throw new System.NotImplementedException();
        }

        public ArrayValue ToArray()
        {
            return this;
        }

        public StructValue ToStruct()
        {
            throw new System.NotImplementedException();
        }
    }
}
